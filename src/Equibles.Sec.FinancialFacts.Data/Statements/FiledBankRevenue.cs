using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>Evidence for a bank's revenue from one filing of one exact span.</summary>
public static class FiledBankRevenue
{
    /// <summary>
    /// A later report may repeat just one component. Cite the newest authoritative report
    /// that states both, unless a higher-ranked filing changes either amount.
    /// </summary>
    public static FinancialFact Confirm(
        FinancialFact selected,
        IEnumerable<FinancialFact> facts,
        Guid interestId,
        Guid otherId
    )
    {
        if (
            selected?.FinancialConceptId != BankTopLine.ConceptId
            || StatementQuarterDerivation.IsDerived(selected)
        )
            return selected;
        if (interestId == otherId || !CurrencyUnits.IsCurrency(selected.Unit))
            return null;

        var filings = facts
            .Where(f =>
                (f.FinancialConceptId == interestId || f.FinancialConceptId == otherId)
                && f.EquityIssuerId == selected.EquityIssuerId
                && f.PeriodStart == selected.PeriodStart
                && f.PeriodEnd == selected.PeriodEnd
                && f.Unit == selected.Unit
                && IsFiled(f)
            )
            .GroupBy(f => (f.AccessionNumber, f.FiledDate, f.Form))
            .OrderBy(g => FinancialFactSourcePriority.Rank(g.Key.Form, selected.PeriodStart, selected.PeriodEnd))
            .ThenByDescending(g => g.Key.FiledDate)
            .ThenByDescending(g => g.Key.AccessionNumber, StringComparer.Ordinal);

        decimal? latestInterest = null;
        decimal? latestOther = null;
        foreach (var filing in filings)
        {
            var interest = filing.Where(f => f.FinancialConceptId == interestId).DistinctBy(f => f.Value).ToList();
            var other = filing.Where(f => f.FinancialConceptId == otherId).DistinctBy(f => f.Value).ToList();
            if (interest.Count > 1 || other.Count > 1)
                return null;
            latestInterest ??= interest.FirstOrDefault()?.Value;
            latestOther ??= other.FirstOrDefault()?.Value;
            if (interest is not [var net] || other is not [var fees])
                continue;
            if (net.Value != latestInterest || fees.Value != latestOther)
                return null;
            var sum = BankTopLine.PickForPeriod(null, net, fees);
            return sum?.Value == selected.Value
                ? sum.Restamped(selected.FiscalYear, selected.FiscalPeriod)
                : null;
        }
        return null;
    }

    // Every form counts: a span only an earnings release states so far is still filed. Periodic
    // reports are ranked first above, never made a condition.
    internal static bool IsFiled(FinancialFact fact) =>
        RevenueFiling.TryOf(fact, out _)
        && !string.IsNullOrWhiteSpace(fact.AccessionNumber)
        && fact.Form != null;
}
