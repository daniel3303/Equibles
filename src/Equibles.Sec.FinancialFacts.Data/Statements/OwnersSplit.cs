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
    /// The totals that leave: those of a fiscal year in one currency whose every filing states both parts beside its
    /// total. A year with an unproven total keeps them all, because a quarter worked out from the parent's year and the
    /// total's months measures nothing (Ecopetrol, 2021: 696B less 1,424B COP).
    /// </summary>
    public static List<FinancialFact> ProvenTotals(
        IEnumerable<FinancialFact> totals,
        IEnumerable<FinancialFact> parents,
        IEnumerable<FinancialFact> minorities
    )
    {
        var parentOf = parents.ToLookup(PeriodInFiling);
        var minoritiesOf = minorities.ToLookup(PeriodInFiling);
        return totals
            .GroupBy(total => (total.EquityIssuerId, total.Unit, total.FiscalYear))
            .Where(year =>
                year.All(total =>
                    parentOf[PeriodInFiling(total)]
                        .Any(parent =>
                            minoritiesOf[PeriodInFiling(total)]
                                .Any(minority => AddsUp(total, parent, minority))
                        )
                )
            )
            .SelectMany(year => year)
            .ToList();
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

    private static (
        Guid IssuerId,
        string AccessionNumber,
        DateOnly Start,
        DateOnly End,
        string Unit
    ) PeriodInFiling(FinancialFact fact) =>
        (fact.EquityIssuerId, fact.AccessionNumber, fact.PeriodStart, fact.PeriodEnd, fact.Unit);
}
