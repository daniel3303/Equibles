using System.Text;
using System.Xml;
using Equibles.Core.Identity;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.Sec.HostedService.Services;

public static class EsefReportEnvelope
{
    public const int MaximumSourceBytes = 300 * 1024 * 1024;
    public const int MaximumEnvelopeBytes = 50 * 1024 * 1024;

    private const string PastLimitMark = "esef-envelope-limit";

    // A report past the envelope limit is refused for its size, a property of the report; every
    // other refusal is a fault in it. The type stays the one callers already catch.
    internal static InvalidDataException PastEnvelopeLimit() =>
        new("Issuer report exceeds the extraction envelope limit.")
        {
            Data = { [PastLimitMark] = true },
        };

    public static bool IsPastEnvelopeLimit(InvalidDataException exception) =>
        exception.Data.Contains(PastLimitMark);

    // Validate identity with Discover first; rendering must keep source names for CSS selectors.
    public static byte[] ForRetrieval(byte[] source) =>
        EsefEnvelopeWriter.Compact(source, requireEsef: true, canonicalize: false);

    /// <summary>
    /// The markup a report's text is read from: its retrieval copy or, past the envelope limit, the
    /// original itself. A figures copy without layout has lost the styles that hide text, so it is
    /// never read for this.
    /// </summary>
    public static string RetrievalMarkup(byte[] source)
    {
        byte[] copy;
        try
        {
            copy = ForRetrieval(source);
        }
        catch (InvalidDataException exception) when (IsPastEnvelopeLimit(exception))
        {
            return Decode(source);
        }
        return Encoding.UTF8.GetString(copy);
    }

    // The copies are UTF-8 whatever their source stated; the original is what its byte-order mark or
    // declaration says, which this reader resolves as the figures' reader does. One it does not know
    // is an XmlException, a refusal.
    public static string Decode(byte[] source)
    {
        using var reader = new XmlTextReader(new MemoryStream(source, writable: false))
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
        };
        reader.Read();
        return (
            reader.Encoding ?? throw new InvalidDataException("Report states no readable encoding.")
        ).GetString(source);
    }

    // The ordinary copy where it fits the limit, else one without the page layout. A copy without
    // layout is no page and no text, so whoever stores it stores the original beside it.
    private static byte[] FiguresCopy(byte[] source, bool requireEsef)
    {
        try
        {
            return FiguresCopyAsFiled(source, requireEsef);
        }
        catch (InvalidDataException exception) when (EsefRefusal.IsRefusal(exception))
        {
            // Two prefixes that differ only by letter case are two prefixes in XML; any other refusal stands.
            if (EsefCaseOnlyPrefixes.Separate(source, out var clash) is not { } separated)
            {
                if (clash != null)
                    throw clash.ToException();
                throw;
            }
            return FiguresCopyAsFiled(separated, requireEsef);
        }
    }

    private static byte[] FiguresCopyAsFiled(byte[] source, bool requireEsef)
    {
        try
        {
            return EsefEnvelopeWriter.Compact(source, requireEsef);
        }
        catch (InvalidDataException exception) when (IsPastEnvelopeLimit(exception))
        {
            return EsefEnvelopeWriter.Compact(EsefSlimReport.Write(source), requireEsef);
        }
    }

    public static byte[] Build(byte[] source, string lei, DateOnly periodEnd) =>
        Prove(
            source,
            html => EsefAnnualPeriod.IsProvenInline(html, lei, periodEnd) ? periodEnd : null
        ).Envelope;

    /// <summary>The figures copy of an annual report and the year it proves, which the catalogue may misdate.</summary>
    public static (byte[] Envelope, DateOnly PeriodEnd) Build(
        byte[] source,
        string lei,
        DateOnly cataloguedEnd,
        DateOnly filingDay
    ) => Prove(source, html => EsefAnnualPeriod.ProveInline(html, lei, cataloguedEnd, filingDay));

    private static (byte[] Envelope, DateOnly PeriodEnd) Prove(
        byte[] source,
        Func<string, DateOnly?> prove
    )
    {
        var envelope = FiguresCopy(source, requireEsef: false);
        var html = Encoding.UTF8.GetString(envelope);
        var periodEnd =
            prove(html)
            ?? throw Unproven(
                html,
                "Issuer report does not prove the registered issuer and annual period."
            );
        return (envelope, periodEnd);
    }

    // A report whose names cannot be read proves nothing, so the rule it broke is the reason, not the missing proof.
    private static InvalidDataException Unproven(string html, string reason) =>
        EsefInlineXbrlParser.Refusal(html)?.ToException() ?? new InvalidDataException(reason);

    public sealed record DiscoveredReport(
        string LegalEntityIdentifier,
        DateOnly PeriodEnd,
        byte[] Envelope
    );

    public static DiscoveredReport Discover(
        byte[] source,
        DateOnly publicationDate,
        DateOnly? annualPeriodStart = null
    )
    {
        if (publicationDate == default)
            throw new InvalidDataException("Report requires a publication date.");
        var envelope = FiguresCopy(source, requireEsef: true);
        var facts = new InlineXbrlParser().Parse(Encoding.UTF8.GetString(envelope));
        var consolidated = facts
            .Where(fact => fact.Dimensions.Count == 0 && fact.ConsolidatedLei != null)
            .ToList();
        var identifiers = consolidated
            .Select(fact => fact.ConsolidatedLei)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (identifiers.Length != 1 || !InternationalSecurityIdentifiers.IsValidLei(identifiers[0]))
            throw new InvalidDataException(
                "Report requires exactly one valid consolidated issuer LEI."
            );
        var supported = consolidated
            .Where(fact =>
                fact.Taxonomy == "ifrs-full"
                && Uri.TryCreate(fact.Namespace, UriKind.Absolute, out var address)
                && address.Host == "xbrl.ifrs.org"
            )
            .ToList();
        var instantEnds = supported
            .Where(fact => fact.IsInstant)
            .Select(fact => fact.PeriodEnd)
            .ToHashSet();
        var annual = supported
            .Where(fact =>
                !fact.IsInstant
                && fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber is >= 350 and <= 380
                && instantEnds.Contains(fact.PeriodEnd)
            )
            .ToArray();
        if (annual.Length == 0)
            throw new InvalidDataException(
                "Report does not prove an annual period and matching instant."
            );
        var periodEnd = annual.Max(fact => fact.PeriodEnd);
        if (periodEnd > publicationDate || supported.Any(fact => fact.PeriodEnd > periodEnd))
            periodEnd =
                EsefReportYear.Find(consolidated, identifiers[0], publicationDate)?.End
                ?? throw new InvalidDataException(
                    "Report has a future or later unsupported annual period."
                );
        if (
            !EsefAnnualPeriod.IsProvenInline(
                Encoding.UTF8.GetString(envelope),
                identifiers[0],
                periodEnd
            )
        )
            throw Unproven(
                Encoding.UTF8.GetString(envelope),
                "Report does not prove an unambiguous annual reporting period."
            );
        if (
            annualPeriodStart.HasValue
            && annual.Any(fact =>
                fact.PeriodEnd == periodEnd && fact.PeriodStart != annualPeriodStart.Value
            )
        )
            throw new InvalidDataException(
                "Annual report start date does not match its official catalogue."
            );
        return new(identifiers[0], periodEnd, envelope);
    }
}
