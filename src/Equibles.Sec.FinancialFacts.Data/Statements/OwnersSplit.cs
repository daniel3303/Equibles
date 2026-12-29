using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The IFRS lines of a payment a filer can state in total, to the parent's shareholders and to the minorities of its
/// subsidiaries. An alias that measures the parent's payment reads the total only while its split is unproven: a line
/// tagged as the parent's can be a mere part of it (Equinor, 2025: 269M of the 4,791M it prints, with no minorities'
/// line), so the total leaves only where the filing's own two lines add up to it (Vinci, 2025: 2,665M and 805M beside
/// 3,469M).
/// </summary>
/// <param name="TotalTag">The IFRS concept of the whole payment, a member of the alias.</param>
/// <param name="ParentTag">The IFRS concept of the parent's part, a later member of the alias.</param>
/// <param name="MinoritiesTag">The IFRS concept of the minorities' part, no member of the alias.</param>
public sealed record OwnersSplit(string TotalTag, string ParentTag, string MinoritiesTag)
{
    /// <summary>
    /// The figures that leave, so that each period a total is stated for reads one measure: the total, or the parent's
    /// line of a filing whose own three figures add up. A fiscal year in one currency reads the parent's only when every
    /// total stated for it is proven, because a quarter worked out from the parent's year and the total's months measures
    /// nothing (Ecopetrol, 2021: 696B less 1,424B COP). The latest of several proven filings then reads the period, as a
    /// restatement does; a parent's line another filing states alone never does.
    /// </summary>
    public static List<FinancialFact> Superseded(
        IReadOnlyCollection<FinancialFact> totals,
        IReadOnlyCollection<FinancialFact> parents,
        IEnumerable<FinancialFact> minorities
    )
    {
        var parentOf = parents.ToLookup(PeriodInFiling);
        var minoritiesOf = minorities.ToLookup(PeriodInFiling);
        // Proven by any filing, whichever fiscal year it stamps: a comparative can carry the next year's stamp.
        var proven = totals
            .SelectMany(total =>
                parentOf[PeriodInFiling(total)]
                    .Where(parent =>
                        minoritiesOf[PeriodInFiling(total)]
                            .Any(minority => AddsUp(total, parent, minority))
                    )
            )
            .ToHashSet();

        var leaving = new List<FinancialFact>();
        var parentsOn = parents.ToLookup(Period);
        foreach (
            var year in totals.GroupBy(total =>
                (total.EquityIssuerId, total.Unit, total.FiscalYear)
            )
        )
        {
            var readsTheParents = year.All(total =>
                parentOf[PeriodInFiling(total)].Any(proven.Contains)
            );
            if (readsTheParents)
                leaving.AddRange(year);
            leaving.AddRange(
                year.Select(Period)
                    .Distinct()
                    .SelectMany(period => parentsOn[period])
                    .Where(parent => !readsTheParents || !proven.Contains(parent))
            );
        }
        return leaving;
    }

    // Companies tag their outflows with either sign, so the sizes are added. A zero for the minorities explains no
    // difference, so beside one the parent's line has to be the total itself.
    private static bool AddsUp(FinancialFact total, FinancialFact parent, FinancialFact minority)
    {
        var gap = Math.Abs(
            Math.Abs(parent.Value) + Math.Abs(minority.Value) - Math.Abs(total.Value)
        );
        return minority.Value == 0m
            ? gap == 0m
            : Rounding(total) + Rounding(parent) + Rounding(minority) is { } allowed
                && gap <= allowed;
    }

    // A figure whose filing states no precision hides no rounding: trailing zeros can be the amount itself.
    private static decimal? Rounding(FinancialFact fact) =>
        fact.Decimals == null ? 0m : CostSign.HalfUnit(fact.Value, fact.Decimals);

    private static (Guid IssuerId, DateOnly Start, DateOnly End, string Unit) Period(
        FinancialFact fact
    ) => (fact.EquityIssuerId, fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    private static (
        Guid IssuerId,
        string AccessionNumber,
        DateOnly Start,
        DateOnly End,
        string Unit
    ) PeriodInFiling(FinancialFact fact) =>
        (fact.EquityIssuerId, fact.AccessionNumber, fact.PeriodStart, fact.PeriodEnd, fact.Unit);
}
