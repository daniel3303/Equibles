using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The picks every single-concept fact series shares. A flow is identified by its fiscal period, so
/// a series holds one fact per <c>(FiscalYear, FiscalPeriod)</c> bucket; a balance or a share count
/// is identified by its as-of date, so it holds one fact per date (see
/// <see cref="FinancialConceptAliases.IsInstant"/>).
/// </summary>
public static class FinancialFactSeriesShaper
{
    /// <summary>
    /// One fact for a fiscal bucket, or null when no fact measures the bucket's granularity.
    /// <paramref name="corroborationContext"/> is the alias's whole history, which a FullYear
    /// transition stub needs; without it such a stub fails closed. <paramref name="unitsContext"/> holds
    /// the rows that settle a filing in two currencies (<see cref="SeriesUnits"/>) for a caller that reads one
    /// period; it lets no stub through.
    /// </summary>
    public static FinancialFact PickBestFact(
        IEnumerable<FinancialFact> bucket,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported = false,
        IReadOnlyCollection<FinancialFact> corroborationContext = null,
        IReadOnlyCollection<FinancialFact> unitsContext = null
    )
    {
        // A quarter reads as the discrete three months, never the year-to-date total a 10-Q tags
        // under the same fiscal Q2/Q3. A duration over the annual ceiling is never a period.
        var candidates = bucket
            .Where(f =>
                f.PeriodType != FactPeriodType.Duration
                || Span(f) is >= 0 and <= FiscalPeriodSpanDays.MaxAnnual
            )
            .ToList();
        if (candidates.Count == 0)
            return null;

        var fiscalPeriod = candidates[0].FiscalPeriod;
        var preferredSpan = candidates
            .Where(f =>
                f.PeriodType != FactPeriodType.Duration
                || (
                    fiscalPeriod == SecFiscalPeriod.FullYear
                        ? Span(f) >= FiscalPeriodSpanDays.MinAnnual
                        : Span(f) <= FiscalPeriodSpanDays.MaxQuarter
                )
            )
            .ToList();
        if (preferredSpan.Count > 0)
        {
            // A period a duration measures is never read off an instant in the same bucket: the
            // instant is a declaration or payment-date disclosure dated after the period end.
            var durations = preferredSpan
                .Where(f => f.PeriodType == FactPeriodType.Duration)
                .ToList();
            candidates = durations.Count > 0 ? durations : preferredSpan;
        }
        else if (fiscalPeriod == SecFiscalPeriod.FullYear)
        {
            // FullYear is the enum's zero value, so unclassified sub-annual spans land here too;
            // only a transition stub its neighbouring years seam in on both sides publishes.
            candidates = candidates
                .Where(f => AnnualTransitionStubs.IsCorroborated(f, corroborationContext))
                .ToList();
            if (candidates.Count == 0)
                return null;
        }
        else
        {
            return null;
        }

        // Reading the history's units is worth it only where the bucket holds several.
        var units =
            candidates.Select(f => f.Unit).Distinct().Count() > 1
                ? new SeriesUnits(unitsContext ?? corroborationContext ?? candidates)
                : null;

        // Latest period end first: a filing re-reports comparative prior periods under its own
        // fiscal identity, and those tie the current figure on span and filed date.
        return OrderByAuthority(
                candidates.OrderByDescending(f => f.PeriodEnd),
                conceptPriority,
                asOriginallyReported,
                units
            )
            .First();
    }

    /// <summary>
    /// One fact per as-of date, for a series of balances or share counts. The value is the most
    /// authoritative filing of that date. The fiscal stamp is the smallest one the date carries, its
    /// own period, should a filing re-report the date under its own identity.
    /// </summary>
    public static List<FinancialFact> PickPerDate(
        IEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported = false
    )
    {
        var instants = facts.Where(f => f.PeriodStart == f.PeriodEnd).ToList();
        var units = new SeriesUnits(instants);
        return instants
            .GroupBy(f => f.PeriodEnd)
            .Select(date =>
            {
                var value = ByAuthority(date, conceptPriority, asOriginallyReported, units)[0];
                var own = date.OrderBy(f => f.FiscalYear).ThenBy(f => f.FiscalPeriod).First();
                return value.FiscalYear == own.FiscalYear && value.FiscalPeriod == own.FiscalPeriod
                    ? value
                    : value.Restamped(own.FiscalYear, own.FiscalPeriod);
            })
            .ToList();
    }

    /// <summary>
    /// The facts of one date in the order <see cref="PickPerDate"/> picks them, so a rule can judge what reads the date
    /// once the first leaves. <paramref name="units"/> are those of the filer's whole series.
    /// </summary>
    internal static IReadOnlyList<FinancialFact> ByAuthority(
        IEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported,
        SeriesUnits units
    ) =>
        OrderByAuthority(facts.OrderBy(_ => 0), conceptPriority, asOriginallyReported, units)
            .ToList();

    /// <summary>
    /// One pick per actual reporting span. A date window can reduce a fiscal bucket to a comparative
    /// re-report of an earlier period; the smallest stamp is that period's own identity.
    /// </summary>
    public static List<FinancialFact> DedupeByReportingSpan(IEnumerable<FinancialFact> picked) =>
        picked
            .GroupBy(f => (f.PeriodStart, f.PeriodEnd, f.PeriodType))
            .Select(g => g.OrderBy(f => f.FiscalYear).ThenBy(f => f.FiscalPeriod).First())
            .ToList();

    // Canonical periodic source (a year the annual report's), then the alias's primary tag, then the
    // latest filing (or the earliest, as originally reported), with the accession as the stable
    // same-day tiebreak, and the filer's own currency within a filing (SeriesUnits).
    private static IOrderedEnumerable<FinancialFact> OrderByAuthority(
        IOrderedEnumerable<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> conceptPriority,
        bool asOriginallyReported,
        SeriesUnits units
    )
    {
        var ranked = facts
            .ThenBy(f => FinancialFactSourcePriority.Rank(f.Form, f.PeriodStart, f.PeriodEnd))
            .ThenBy(f => conceptPriority.GetValueOrDefault(f.FinancialConceptId, int.MaxValue));
        var byFiling = asOriginallyReported
            ? ranked.ThenBy(f => f.FiledDate).ThenBy(f => f.AccessionNumber)
            : ranked.ThenByDescending(f => f.FiledDate).ThenByDescending(f => f.AccessionNumber);
        return units?.Settle(byFiling) ?? byFiling;
    }

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
}
