using System.IO.Compression;
using System.Runtime.CompilerServices;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using static Equibles.Holdings.HostedService.Services.HoldingsParsingHelper;

namespace Equibles.Holdings.HostedService.Services;

internal static class HoldingsCusipArchiveScanner
{
    // One position grain the importer stores apart: a scanned CUSIP in the filer's own spelling,
    // which a replay matches stored rows on exactly, as shares or principal, outright or as an option.
    internal readonly record struct Position(
        string Cusip,
        ShareType ShareType,
        OptionType? OptionType
    );

    internal sealed record Filing(
        string AccessionNumber,
        string Cik,
        DateOnly FilingDate,
        DateOnly ReportDate,
        // The filed quantity of each position, summed over its rows as the importer sums them.
        IReadOnlyDictionary<Position, long> Positions,
        // False when a matched row lacked a kind, a readable value or a positive quantity, or
        // carried its value as its share count.
        bool PositionsRead,
        // True when a RESTATEMENT in the same archive is the base of its filer's book for the
        // period: the import drops this filing and that amendment alone speaks for the quarter.
        bool Restated
    )
    {
        public bool IsAmendment { get; init; }
        public bool IncompleteSource { get; init; }

        // The VALUE of each position as filed, summed over the same rows as its quantity. A filing is
        // in thousands of dollars or in dollars by its date. An unread CUSIP may have a partial sum.
        public IReadOnlyDictionary<Position, long> FiledValues { get; init; } =
            new Dictionary<Position, long>();

        // The scanned CUSIPs whose own rows make PositionsRead false. The others are stated plainly,
        // whatever else was scanned for and found in the same filing.
        public IReadOnlySet<string> UnreadCusips { get; init; } = new HashSet<string>();

        // The filer's title of class for each CUSIP: that of its largest outright share row, else of
        // its first row. Absent when the filer gives none.
        public IReadOnlyDictionary<string, string> ClassTitles { get; init; } =
            new Dictionary<string, string>();
    }

    // Every affected filing, not only each filer's earliest: recovery skips a stored tail that an
    // earlier filing left unchanged, so a later affected filing must be queued in its own right.
    internal static async Task<IReadOnlyList<Filing>> FindAffectedFilings(
        ZipArchive archive,
        HashSet<string> cusips,
        DateOnly minReportDate,
        CancellationToken cancellationToken,
        bool requireNumericFiledValues = true
    )
    {
        // Read the original source, before amendment deduplication and CUSIP mapping:
        // an unresolved position has no stored holding from which to discover its filer.
        var accessions = new Dictionary<string, Dictionary<Position, long>>(StringComparer.Ordinal);
        var titles = new Dictionary<string, Dictionary<string, (string Title, long Quantity)>>(
            StringComparer.Ordinal
        );
        var values = new Dictionary<string, Dictionary<Position, long>>(StringComparer.Ordinal);
        var incomplete = new HashSet<string>(StringComparer.Ordinal);
        var unread = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        await foreach (
            var row in Read(
                archive,
                "INFOTABLE.tsv",
                ["ACCESSION_NUMBER", "CUSIP"],
                cancellationToken,
                // A missing kind column leaves the grain unknown; it never reads as outright shares.
                optional: ["SSHPRNAMTTYPE", "PUTCALL", "SSHPRNAMT", "VALUE", "TITLEOFCLASS"]
            )
        )
        {
            var cusip = GetValue(row, "CUSIP");
            if (cusips.Contains(cusip))
            {
                var accession = GetValue(row, "ACCESSION_NUMBER");
                if (string.IsNullOrWhiteSpace(accession))
                    throw new InvalidDataException("A matching CUSIP has no accession number.");
                if (!accessions.TryGetValue(accession, out var named))
                    accessions[accession] = named = [];
                if (!values.TryGetValue(accession, out var valued))
                    values[accession] = valued = [];
                // The importer may recover a zero quantity from the listing's price, and rewrites
                // a share count that repeats the filed value, so neither row says what is stored.
                var quantity = ParseLong(row.GetValueOrDefault("SSHPRNAMT"));
                var rawValue = GetValue(row, "VALUE");
                // A failed parse contributes zero to the sum, so evidence needs a successful
                // parse on every row to distinguish a complete total from a partial one.
                var valueRead = long.TryParse(rawValue, out var value);
                var position = new Position(
                    cusip,
                    ParseShareType(GetValue(row, "SSHPRNAMTTYPE")),
                    ParseOptionType(GetValue(row, "PUTCALL"))
                );
                if (
                    row.GetValueOrDefault("SSHPRNAMTTYPE") == null
                    || row.GetValueOrDefault("PUTCALL") == null
                    || !valueRead
                    || !long.TryParse(row.GetValueOrDefault("SSHPRNAMT"), out _)
                )
                    incomplete.Add(accession);
                if (
                    row.GetValueOrDefault("SSHPRNAMTTYPE") == null
                    || row.GetValueOrDefault("PUTCALL") == null
                    || (requireNumericFiledValues ? !valueRead : rawValue == null)
                    || quantity <= 0
                    || (position.ShareType == ShareType.Shares && quantity == value)
                )
                {
                    if (!unread.TryGetValue(accession, out var odd))
                        unread[accession] = odd = new(StringComparer.OrdinalIgnoreCase);
                    odd.Add(cusip);
                }
                named[position] = named.GetValueOrDefault(position) + quantity;
                valued[position] = valued.GetValueOrDefault(position) + value;
                if (GetValue(row, "TITLEOFCLASS") is { Length: > 0 } title)
                    KeepTitle(titles, accession, position, title, quantity);
            }
        }
        // As the importer reads them: the last row it accepts stands for its accession, so a
        // notice, an off-quarter report or one before the import floor never displaces a report.
        var found = new Dictionary<string, Filing>(StringComparer.Ordinal);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        await foreach (
            var row in Read(
                archive,
                "SUBMISSION.tsv",
                ["ACCESSION_NUMBER", "CIK", "FILING_DATE", "PERIODOFREPORT", "SUBMISSIONTYPE"],
                cancellationToken
            )
        )
        {
            var accession = GetValue(row, "ACCESSION_NUMBER");
            if (!accessions.TryGetValue(accession, out var named))
                continue;
            listed.Add(accession);
            var form = GetValue(row, "SUBMISSIONTYPE");
            if (string.IsNullOrWhiteSpace(form))
                throw new InvalidDataException($"Matched submission {accession} has no form type.");
            if (!HoldingsImportService.AcceptsSubmissionRow(row, minReportDate))
                continue;
            // The importer stores positions only from a form its filing-type map reads as a 13F
            // report. A notice (13F-NT) can carry info-table rows, and recovery has none to replay.
            if (form.ToHoldingsFilingType() != FilingType.Form13F)
            {
                found.Remove(accession);
                continue;
            }
            var cik = NormalizeCik(GetValue(row, "CIK"));
            if (
                cik == null
                || !TryParseDateOnly(GetValue(row, "FILING_DATE"), out var filed)
                || !TryParseDateOnly(GetValue(row, "PERIODOFREPORT"), out var report)
            )
                throw new InvalidDataException($"Incomplete matched submission {accession}.");
            found[accession] = new Filing(
                accession,
                cik,
                filed,
                report,
                named,
                PositionsRead: !unread.ContainsKey(accession),
                Restated: false
            )
            {
                IsAmendment = form.IsAmendmentFormType(),
                IncompleteSource = incomplete.Contains(accession),
                FiledValues = values[accession],
                UnreadCusips = unread.GetValueOrDefault(accession) ?? [],
                ClassTitles = titles.TryGetValue(accession, out var stated)
                    ? stated.ToDictionary(
                        entry => entry.Key,
                        entry => entry.Value.Title,
                        StringComparer.OrdinalIgnoreCase
                    )
                    : new Dictionary<string, string>(),
            };
        }
        if (listed.Count != accessions.Count)
            throw new InvalidDataException("Matched accessions are missing from SUBMISSION.tsv.");
        var restated = await HoldingsImportService.ReadRestatedSubmissions(archive, minReportDate);
        return found
            .Values.Select(row => row with { Restated = restated.Contains(row.AccessionNumber) })
            .OrderBy(row => row.FilingDate)
            .ThenBy(row => row.AccessionNumber, StringComparer.Ordinal)
            .ToList();
    }

    private static void KeepTitle(
        Dictionary<string, Dictionary<string, (string Title, long Quantity)>> titles,
        string accession,
        Position position,
        string title,
        long quantity
    )
    {
        if (!titles.TryGetValue(accession, out var stated))
            titles[accession] = stated = new(StringComparer.OrdinalIgnoreCase);
        // Below any share row, so an option's or a bond's title stands only when no share row does.
        var weight = position is { ShareType: ShareType.Shares, OptionType: null }
            ? quantity
            : long.MinValue;
        if (!stated.TryGetValue(position.Cusip, out var kept) || weight > kept.Quantity)
            stated[position.Cusip] = (title, weight);
    }

    private static async IAsyncEnumerable<Dictionary<string, string>> Read(
        ZipArchive archive,
        string name,
        string[] required,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        string[] optional = null
    )
    {
        var entry = FindEntry(archive, name) ?? throw new InvalidDataException($"Missing {name}.");
        await using var stream = entry.Open();
        using var reader = new StreamReader(stream);
        var header = await reader.ReadLineAsync(cancellationToken);
        var columns = header?.Split('\t').Select(column => column.Trim()).ToArray() ?? [];
        var selected = required
            .Select(column =>
            {
                var matches = Enumerable
                    .Range(0, columns.Length)
                    .Where(index =>
                        columns[index].Equals(column, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException(
                        $"Missing or duplicate {column} column in {name}."
                    );
                return (Name: column, Index: matches[0]);
            })
            .ToArray();
        var lastRequiredIndex = selected.Max(column => column.Index);
        // A kind column declared twice is read as absent: the importer's pick between the two
        // cells depends on each row's length.
        var extras = (optional ?? [])
            .Select(column =>
                (
                    Name: column,
                    Indexes: Enumerable
                        .Range(0, columns.Length)
                        .Where(index =>
                            columns[index].Equals(column, StringComparison.OrdinalIgnoreCase)
                        )
                        .ToArray()
                )
            )
            .Where(column => column.Indexes.Length == 1)
            .Select(column => (column.Name, Index: column.Indexes[0]))
            .ToArray();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var values = line.Split('\t');
            if (values.Length <= lastRequiredIndex)
                throw new InvalidDataException($"Missing required fields in {name}.");
            // Match the importer’s tolerance for extra columns and omitted unused suffixes;
            // empty positional fields must not shift the accession or CUSIP column.
            var row = selected.ToDictionary(
                column => column.Name,
                column => values[column.Index].Trim(),
                StringComparer.OrdinalIgnoreCase
            );
            foreach (var column in extras)
                row[column.Name] =
                    column.Index < values.Length ? values[column.Index].Trim() : null;
            yield return row;
        }
    }
}
