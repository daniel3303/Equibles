using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using Equibles.Sec.HostedService.Models;

namespace Equibles.Sec.HostedService.Helpers;

/// <summary>
/// Reads the fee tables of SEC's prospectus data set: one per filing and share class, from the
/// submission, series and class, number and text tables. Only prospectuses in use count; a filing
/// that proposes one is left out.
/// </summary>
public static partial class ProspectusDataSetParser
{
    private const string ProspectusDateTag = "ProspectusDate";
    private const string WaiverEndDateTag = "FeeWaiverOrReimbursementOverAssetsDateOfTermination";
    private const string TotalTag = "ExpensesOverAssets";
    private const string NetTag = "NetExpensesOverAssets";
    private const string WaiverTag = "FeeWaiverOrReimbursementOverAssets";
    private const string ClassAxis = "Class";
    private const string SeriesAxis = "LegalEntity";
    private const string DocumentAxis = "DocumentInformationDocument";

    // The data set writes this for a figure its filer calls exact, and its negative for none given.
    private const int ExactDecimals = 32767;

    // 485BPOS takes effect without SEC's approval, and 497 files the prospectus or supplement in use.
    private static readonly HashSet<string> ProspectusForms = new(StringComparer.Ordinal)
    {
        "485BPOS",
        "497",
        "497K",
    };

    private static readonly HashSet<string> ProposalForms = new(StringComparer.Ordinal)
    {
        "485APOS",
        "N-1A",
        "N-1A/A",
    };

    private static readonly Dictionary<string, Action<ProspectusFeeData, decimal>> FeeLines = new(
        StringComparer.Ordinal
    )
    {
        ["ManagementFeesOverAssets"] = (fee, value) => fee.ManagementFee = value,
        ["DistributionAndService12b1FeesOverAssets"] = (fee, value) => fee.DistributionFee = value,
        ["DistributionOrSimilarNon12b1FeesOverAssets"] = (fee, value) =>
            fee.NonPlanDistributionFee = value,
        ["OtherExpensesOverAssets"] = (fee, value) => fee.OtherExpenses = value,
        ["AcquiredFundFeesAndExpensesOverAssets"] = (fee, value) => fee.AcquiredFundFees = value,
        [TotalTag] = (fee, value) => fee.TotalExpenses = value,
        [WaiverTag] = (fee, value) => fee.FeeWaiver = value,
        [NetTag] = (fee, value) => fee.NetExpenses = value,
    };

    [GeneratedRegex(@"^\d{10}-\d{2}-\d{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccessionPattern();

    [GeneratedRegex(@"^C\d{9}$", RegexOptions.CultureInvariant)]
    private static partial Regex ClassIdPattern();

    [GeneratedRegex(@"^S\d{9}$", RegexOptions.CultureInvariant)]
    private static partial Regex SeriesIdPattern();

    public static ProspectusDataSetData Parse(ZipArchive archive) =>
        Parse(archive, CancellationToken.None);

    internal static ProspectusDataSetData Parse(
        ZipArchive archive,
        CancellationToken cancellationToken
    )
    {
        var data = new ProspectusDataSetData();
        var filings = ReadFilings(archive, data, cancellationToken);
        var (header, recorded) = ReadClasses(archive, cancellationToken);
        var tables = ReadFeeTables(archive, filings, cancellationToken);
        ReadDates(archive, filings, cancellationToken);

        foreach (var fee in tables.Values.Select(table => ToFee(table, header, recorded)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fee == null)
                data.UnattributedCount++;
            else
                data.Fees.Add(fee);
        }
        return data;
    }

    private static Dictionary<string, Filing> ReadFilings(
        ZipArchive archive,
        ProspectusDataSetData data,
        CancellationToken cancellationToken
    )
    {
        using var table = ProspectusDataSetTable.Open(
            archive,
            "sub",
            "adsh",
            "cik",
            "form",
            "filed",
            "effdate",
            "nciks"
        );
        var filings = new Dictionary<string, Filing>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in table.Rows())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var accession = table.Value(row, "adsh");
            if (accession == null || !AccessionPattern().IsMatch(accession) || !seen.Add(accession))
                throw new InvalidDataException(
                    $"Prospectus data set table sub has a repeated or malformed accession number '{accession}'."
                );
            var form = table.Value(row, "form");
            if (form == null || !ProspectusForms.Contains(form))
            {
                if (form != null && ProposalForms.Contains(form))
                    data.ProposalCount++;
                else
                    data.UnknownForms.Add(form);
                continue;
            }
            filings[accession] = new Filing
            {
                AccessionNumber = accession,
                Form = form,
                Cik = table.Value(row, "nciks") == "1" ? table.Value(row, "cik") : null,
                FilingDate =
                    CompactDate(table.Value(row, "filed"))
                    ?? throw new InvalidDataException(
                        $"Prospectus filing {accession} has no filing date."
                    ),
                EffectiveDate = CompactDate(table.Value(row, "effdate")),
            };
        }
        data.AccessionNumbers.AddRange(seen);
        return filings;
    }

    // The classes each EDGAR header lists, and the one series each class is recorded under.
    private static (
        Dictionary<(string Accession, string ClassId), HeaderClass> Header,
        Dictionary<string, HeaderClass> Recorded
    ) ReadClasses(ZipArchive archive, CancellationToken cancellationToken)
    {
        using var table = ProspectusDataSetTable.Open(
            archive,
            "scn",
            "adsh",
            "seriesid",
            "classid",
            "classname"
        );
        var header = new Dictionary<(string, string), HeaderClass>();
        var recorded = new Dictionary<string, HeaderClass>(StringComparer.Ordinal);
        foreach (var row in table.Rows())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var classId = table.Value(row, "classid");
            var seriesId = table.Value(row, "seriesid");
            if (classId == null || seriesId == null)
                continue;
            var listed = new HeaderClass(
                seriesId,
                WebUtility.HtmlDecode(table.Value(row, "classname"))
            );
            header[(table.Value(row, "adsh"), classId)] = listed;
            recorded[classId] = listed;
        }
        return (header, recorded);
    }

    private static Dictionary<(string Accession, string ClassId), FeeTable> ReadFeeTables(
        ZipArchive archive,
        Dictionary<string, Filing> filings,
        CancellationToken cancellationToken
    )
    {
        using var table = ProspectusDataSetTable.Open(
            archive,
            "num",
            "adsh",
            "tag",
            "version",
            "uom",
            "otherdims",
            "iprx",
            "value",
            "dcml"
        );
        var tables = new Dictionary<(string, string), FeeTable>();
        foreach (var row in table.Rows())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tag = table.Value(row, "tag");
            // A repeated fact carries iprx above zero, the less precise copy last.
            if (
                tag == null
                || !FeeLines.ContainsKey(tag)
                || table.Value(row, "iprx") is not (null or "0")
                || !IsStandardTag(table.Value(row, "version"))
                || !filings.TryGetValue(table.Value(row, "adsh") ?? "", out var filing)
                || table.Value(row, "value") is not { } text
            )
                continue;
            // The data set's own class and series columns name another class of the filing when the
            // header does not list the tagged one, so only the tagged context identifies the row.
            var context = Context(table.Value(row, "otherdims"));
            if (
                !context.TryGetValue(ClassAxis, out var classId)
                || !ClassIdPattern().IsMatch(classId)
            )
                continue;
            if (table.Value(row, "uom") != "pure")
                throw new InvalidDataException(
                    $"Prospectus filing {filing.AccessionNumber} states {tag} in '{table.Value(row, "uom")}'."
                );
            if (
                // numeric(12,8) rounds before checking its four integer digits. Keep the filed value.
                !decimal.TryParse(
                    text,
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,
                    out var value
                )
                || Math.Abs(decimal.Round(value, 8, MidpointRounding.AwayFromZero)) >= 10000m
            )
                throw new InvalidDataException(
                    $"Prospectus filing {filing.AccessionNumber} states {tag} as '{text}'."
                );

            var key = (filing.AccessionNumber, classId);
            if (!tables.TryGetValue(key, out var fees))
                tables[key] = fees = new FeeTable { Filing = filing, ClassId = classId };
            if (
                context.TryGetValue(SeriesAxis, out var series) && SeriesIdPattern().IsMatch(series)
            )
                fees.TaggedSeries.Add(series);
            if (context.TryGetValue(DocumentAxis, out var prospectus))
                fees.Documents.Add(prospectus);
            if (!fees.Values.TryGetValue(tag, out var values))
                fees.Values[tag] = values = [];
            values.Add(value);
            if (tag is TotalTag or NetTag)
                fees.Decimals = Math.Max(fees.Decimals, Decimals(table.Value(row, "dcml")));
        }
        return tables;
    }

    private static void ReadDates(
        ZipArchive archive,
        Dictionary<string, Filing> filings,
        CancellationToken cancellationToken
    )
    {
        using var table = ProspectusDataSetTable.Open(
            archive,
            "txt",
            "adsh",
            "tag",
            "version",
            "otherdims",
            "value"
        );
        foreach (var row in table.Rows())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tag = table.Value(row, "tag");
            if (
                tag is not (ProspectusDateTag or WaiverEndDateTag)
                || !filings.TryGetValue(table.Value(row, "adsh") ?? "", out var filing)
                || table.Value(row, "value") is not { } value
            )
                continue;
            var context = Context(table.Value(row, "otherdims"));
            if (tag == ProspectusDateTag)
            {
                if (
                    DateOnly.TryParseExact(
                        value,
                        "yyyy-MM-dd",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var date
                    )
                )
                    filing.ProspectusDates.Add(
                        new ProspectusDateFact(context.GetValueOrDefault(DocumentAxis), date)
                    );
            }
            else if (IsStandardTag(table.Value(row, "version")))
            {
                filing.WaiverEnds.Add(
                    new WaiverEndFact(
                        context.GetValueOrDefault(ClassAxis),
                        context.GetValueOrDefault(SeriesAxis),
                        context.GetValueOrDefault(DocumentAxis),
                        WaiverEndDate.Parse(value)
                    )
                );
            }
        }
    }

    // Null when the filer's series tag contradicts SEC's record of the class: one of the two tags is
    // then wrong, and the table could be another fund's.
    private static ProspectusFeeData ToFee(
        FeeTable table,
        Dictionary<(string, string), HeaderClass> header,
        Dictionary<string, HeaderClass> recorded
    )
    {
        var filing = table.Filing;
        var isListed = header.TryGetValue((filing.AccessionNumber, table.ClassId), out var known);
        var isRecorded = isListed || recorded.TryGetValue(table.ClassId, out known);
        if (
            table.TaggedSeries.Count > 1
            || table.TaggedSeries.Count == 0 && !isListed
            || isRecorded && table.TaggedSeries.Any(series => series != known.SeriesId)
        )
            return null;

        var fee = new ProspectusFeeData
        {
            AccessionNumber = filing.AccessionNumber,
            FormType = filing.Form,
            FilingDate = filing.FilingDate,
            Cik = filing.Cik,
            ClassId = table.ClassId,
            SeriesId = known?.SeriesId ?? table.TaggedSeries.Single(),
            IsSeriesProven = isRecorded,
            ClassName = known?.ClassName,
            ProspectusDate = ProspectusDate(filing, table.Documents),
            EffectiveDate = filing.EffectiveDate,
            FiledDecimals = table.Decimals is 0 or ExactDecimals ? null : table.Decimals,
            HasConflictingValues = table.Values.Values.Any(values => values.Count > 1),
        };
        foreach (var (tag, values) in table.Values)
            if (values.Count == 1)
                FeeLines[tag](fee, values.Single());
        if (fee.FeeWaiver != null || fee.NetExpenses != null)
            fee.WaiverEndDate = WaiverEnd(filing, table.ClassId, fee.SeriesId, table.Documents);
        return fee;
    }

    // A filing can carry several prospectuses, each dated under a name of its own that need not match
    // the name its fee table uses, so a date counts only when no other date could apply. A
    // co-registrant's date stays among the filing-wide ones: it names the registrant only in words.
    private static DateOnly? ProspectusDate(Filing filing, HashSet<string> documents)
    {
        var facts = filing.ProspectusDates;
        var dates = facts
            .Where(fact => fact.Document != null && documents.Contains(fact.Document))
            .ToList();
        if (dates.Count == 0)
            dates = facts.Where(fact => fact.Document == null).ToList();
        if (dates.Count == 0)
            dates = facts;
        return Single(dates.Select(fact => (DateOnly?)fact.Date));
    }

    // The class's own tag wins over the series-wide one, and a tag on another prospectus document in
    // the same filing never crosses over. Several dates, or one that is not a plain date, leave the
    // end unknown.
    private static DateOnly? WaiverEnd(
        Filing filing,
        string classId,
        string seriesId,
        HashSet<string> documents
    )
    {
        var classFacts = filing.WaiverEnds.Where(fact => fact.ClassId == classId).ToList();
        var facts =
            documents.Count > 0 ? DocumentScoped(classFacts, documents)
            : classFacts.Any(fact => fact.Document == null)
                ? classFacts.Where(fact => fact.Document == null).ToList()
            : classFacts;
        if (facts.Count == 0)
            facts = DocumentScoped(
                filing.WaiverEnds.Where(fact => fact.ClassId == null && fact.SeriesId == seriesId),
                documents
            );
        return Single(facts.Select(fact => fact.Date));
    }

    private static List<WaiverEndFact> DocumentScoped(
        IEnumerable<WaiverEndFact> facts,
        HashSet<string> documents
    )
    {
        var matching = facts
            .Where(fact => fact.Document != null && documents.Contains(fact.Document))
            .ToList();
        return matching.Count > 0 ? matching : facts.Where(fact => fact.Document == null).ToList();
    }

    private static DateOnly? Single(IEnumerable<DateOnly?> dates)
    {
        var distinct = dates.Distinct().ToList();
        return distinct.Count == 1 ? distinct[0] : null;
    }

    private static bool IsStandardTag(string version) =>
        version != null
        && (
            version.StartsWith("oef/", StringComparison.OrdinalIgnoreCase)
            || version.StartsWith("rr/", StringComparison.OrdinalIgnoreCase)
        );

    // "Class=C000033067;LegalEntity=S000012125;"
    private static Dictionary<string, string> Context(string dimensions)
    {
        var context = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (dimensions ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator > 0)
                context[part[..separator]] = part[(separator + 1)..];
        }
        return context;
    }

    private static int Decimals(string value) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
        && n > 0
            ? n
            : 0;

    private static DateOnly? CompactDate(string value) =>
        value == null ? null
        : DateOnly.TryParseExact(
            value,
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
        : throw new InvalidDataException(
            $"The prospectus data set has a malformed date '{value}'."
        );

    private sealed record HeaderClass(string SeriesId, string ClassName);

    private sealed record ProspectusDateFact(string Document, DateOnly Date);

    private sealed record WaiverEndFact(
        string ClassId,
        string SeriesId,
        string Document,
        DateOnly? Date
    );

    private sealed class Filing
    {
        public string AccessionNumber { get; init; }
        public string Form { get; init; }
        public string Cik { get; init; }
        public DateOnly FilingDate { get; init; }
        public DateOnly? EffectiveDate { get; init; }
        public List<ProspectusDateFact> ProspectusDates { get; } = [];
        public List<WaiverEndFact> WaiverEnds { get; } = [];
    }

    private sealed class FeeTable
    {
        public Filing Filing { get; init; }
        public string ClassId { get; init; }
        public HashSet<string> TaggedSeries { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Documents { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<decimal>> Values { get; } = new(StringComparer.Ordinal);
        public int Decimals { get; set; }
    }
}
