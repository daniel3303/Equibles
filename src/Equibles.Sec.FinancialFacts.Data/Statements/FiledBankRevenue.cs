using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>Evidence for a bank's revenue from one filing of one exact span.</summary>
public static class FiledBankRevenue
{
    /// <summary>
    /// The sum of the newest authoritative report that states both components, or null when a report ranked above
    /// it changes either one beyond rounding. A later report may repeat just one component, rounded more coarsely,
    /// so <paramref name="selected"/> names the period and never the amount. Reports that date the period a day
    /// apart speak of one period, while both components of a sum always come from one report's own dates. A
    /// worked-out sum stands unless the reports contradict the figure they state for its period.
    /// </summary>
    public static FinancialFact Confirm(
        FinancialFact selected,
        IEnumerable<FinancialFact> facts,
        Guid interestId,
        Guid otherId
    )
    {
        if (selected?.FinancialConceptId != BankTopLine.ConceptId)
            return selected;
        var workedOut = StatementQuarterDerivation.IsDerived(selected) ? selected : null;
        if (interestId == otherId || !CurrencyUnits.IsCurrency(selected.Unit))
            return workedOut;

        var period = RevenuePeriod.Of(selected);
        var filings = facts
            .Where(f =>
                (f.FinancialConceptId == interestId || f.FinancialConceptId == otherId)
                && RevenuePeriod.Of(f).IsSamePeriodAs(period)
                && IsFiled(f)
            )
            .GroupBy(f => (f.AccessionNumber, f.FiledDate, f.Form, f.PeriodStart, f.PeriodEnd))
            .OrderBy(g =>
                FinancialFactSourcePriority.Rank(g.Key.Form, g.Key.PeriodStart, g.Key.PeriodEnd)
            )
            .ThenByDescending(g => g.Key.FiledDate)
            .ThenByDescending(g => g.Key.AccessionNumber, StringComparer.Ordinal)
            .ThenByDescending(g => (g.Key.PeriodStart, g.Key.PeriodEnd));

        decimal? latestInterest = null;
        decimal? latestOther = null;
        foreach (var filing in filings)
        {
            var interest = filing
                .Where(f => f.FinancialConceptId == interestId)
                .DistinctBy(f => f.Value)
                .ToList();
            var other = filing
                .Where(f => f.FinancialConceptId == otherId)
                .DistinctBy(f => f.Value)
                .ToList();
            if (interest.Count > 1 || other.Count > 1)
                return null;
            latestInterest ??= interest.FirstOrDefault()?.Value;
            latestOther ??= other.FirstOrDefault()?.Value;
            if (interest is not [var net] || other is not [var fees])
                continue;
            if (
                !SameWithinRounding(net.Value, latestInterest.Value)
                || !SameWithinRounding(fees.Value, latestOther.Value)
            )
                return null;
            return workedOut
                ?? BankTopLine
                    .PickForPeriod(null, net, fees)
                    ?.Restamped(selected.FiscalYear, selected.FiscalPeriod);
        }
        return workedOut;
    }

    /// <summary>
    /// Two reports' figures for one line that rounding alone sets apart: one is the other rounded more coarsely
    /// (F.N.B. repeats 172,752,000 as 173,000,000), or both are rounded alike and differ by one unit, as
    /// subtractions of rounded figures do (S&amp;T Bancorp, 11,416,000 and 11,415,000).
    /// </summary>
    internal static bool SameWithinRounding(decimal left, decimal right) =>
        left == right
        || (
            left != 0m
            && right != 0m
            && (
                GrossProfitMistag.SameFigure(left, right)
                || Math.Abs(left - right)
                    <= Math.Min(
                        GrossProfitMistag.RoundingUnit(left),
                        GrossProfitMistag.RoundingUnit(right)
                    )
            )
        );

    // Every form counts: a span only an earnings release states so far is still filed. Periodic
    // reports are ranked first above, never made a condition.
    internal static bool IsFiledBy(FinancialFact fact, FinancialFact cutoff) =>
        fact.FiledDate < cutoff.FiledDate
        || fact.FiledDate == cutoff.FiledDate
            && string.CompareOrdinal(fact.AccessionNumber, cutoff.AccessionNumber) <= 0;

    internal static bool IsFiled(FinancialFact fact) =>
        RevenueFiling.TryOf(fact, out _)
        && !string.IsNullOrWhiteSpace(fact.AccessionNumber)
        && fact.Form != null;
}
