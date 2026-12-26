using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

public static class EsefAnnualPeriod
{
    public static bool IsProvenInline(string html, string issuerLei, DateOnly periodEnd) =>
        EsefInlineXbrlParser.TryParse(html, out var facts)
        && IsProven(facts, issuerLei, periodEnd)
        && EsefDeclaredReportingPeriod.AllowsAnnual(html, issuerLei, periodEnd);

    public static bool IsProven(
        IEnumerable<ParsedXbrlFact> facts,
        string issuerLei,
        DateOnly periodEnd
    )
    {
        var matching = EsefReportYear.OfIssuer(facts, issuerLei);
        // A year followed by later figures needs the whole statement; without any, one flow and one balance do.
        if (
            matching.Any(fact => fact.PeriodEnd > periodEnd)
            && EsefReportYear.Find(matching, issuerLei, periodEnd)?.End != periodEnd
        )
            return false;

        var current = matching
            .Where(fact => fact.PeriodEnd == periodEnd)
            .GroupBy(fact => (fact.Tag, fact.Unit, fact.PeriodStart, fact.IsInstant))
            .Where(group => group.Select(fact => fact.Value).Distinct().Take(2).Count() == 1)
            .Select(group => group.First())
            .ToList();
        return current.Any(fact => fact.IsInstant)
            && current.Any(fact =>
                !fact.IsInstant && EsefReportYear.IsFullYear(fact.PeriodStart, fact.PeriodEnd)
            );
    }

    /// <summary>
    /// The last day of the year an inline report proves: the day it is catalogued under, or else the year it states
    /// itself, because a catalogue can take the date of one later figure. Null when it proves none.
    /// </summary>
    public static DateOnly? ProveInline(
        string html,
        string issuerLei,
        DateOnly cataloguedEnd,
        DateOnly filingDay
    ) =>
        EsefInlineXbrlParser.TryParse(html, out var facts)
        && Prove(facts, issuerLei, cataloguedEnd, filingDay) is { } end
        && EsefDeclaredReportingPeriod.AllowsAnnual(html, issuerLei, end)
            ? end
            : null;

    /// <inheritdoc cref="ProveInline" />
    public static DateOnly? Prove(
        IReadOnlyCollection<ParsedXbrlFact> facts,
        string issuerLei,
        DateOnly cataloguedEnd,
        DateOnly filingDay
    )
    {
        // The catalogue can repeat a mistyped future date. Clamping it to filing day would
        // let the weaker catalogue test invent a period on that day.
        var filed = EsefReportYear.Usable(filingDay);
        if (
            EsefReportYear.Usable(cataloguedEnd)
            && (!filed || cataloguedEnd <= filingDay)
            && IsProven(facts, issuerLei, cataloguedEnd)
        )
            return cataloguedEnd;
        return
            filed
            && EsefReportYear.Find(facts, issuerLei, filingDay) is { } year
            && IsProven(facts, issuerLei, year.End)
            ? year.End
            : null;
    }
}
