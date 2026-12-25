using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;

/// <summary>
/// A bank's revenue rows as the fact series shows them, one a fiscal period, for a statement that shows one of
/// them. Whether a bank's revenue is its own tag or its bank sum is decided by its whole history
/// (<see cref="BankTopLine"/>), which the statement's one period cannot tell.
/// </summary>
public static class BankRevenueSeries
{
    /// <summary>The rows; none for an issuer that does not state both parts of the bank sum.</summary>
    /// <param name="reportedStatements">What a later report's year is read from; null replaces none.</param>
    /// <param name="asFirstFiled">Whether the host shows a restated year's fourth quarter as first filed.</param>
    public static async Task<List<FinancialFact>> Load(
        StatementFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        IQueryable<ReportedFinancialStatement> reportedStatements,
        RevenueTotalsOptIn revenueTotalsOptIn,
        Guid issuerId,
        bool asFirstFiled,
        CancellationToken cancellationToken = default
    )
    {
        var bank = await BankTopLineFacts.Load(
            financialFactRepository,
            financialConceptRepository,
            issuerId,
            cancellationToken
        );
        if (!bank.AreABanks)
            return [];

        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var refs);
        var (ownPriority, conceptsById) = await new FinancialConceptResolver(
            financialFactRepository,
            financialConceptRepository
        ).ResolveConcepts(refs);
        var revenueIds = ownPriority.Keys.ToList();
        var revenue = await financialFactRepository
            .GetConsolidatedByIssuerId(issuerId)
            .Where(f => revenueIds.Contains(f.FinancialConceptId))
            .ToListAsync(cancellationToken);
        var totals = await RevenueTotalFacts.LoadComparable(
            revenueTotalsOptIn,
            financialFactRepository,
            financialConceptRepository,
            [issuerId],
            cancellationToken
        );
        var (facts, priority) = bank.Fold(revenue, ownPriority, totals);
        var picked = FlowFactRows.PickWithDerivedQuarters(
            facts,
            priority,
            StatementQuarterDerivation.IsNonNegative(BankTopLine.RevenueAlias),
            totals,
            revenue,
            new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
            asFirstFiled
        );
        var rows = await LaterReportRevenueFacts.Replace(
            financialFactRepository,
            reportedStatements,
            picked,
            priority.Keys.ToList(),
            conceptsById,
            cancellationToken
        );
        var restated = picked
            .Zip(rows)
            .Where(year => !ReferenceEquals(year.First, year.Second))
            .Select(year => year.Second)
            .ToList();
        return asFirstFiled && restated.Count > 0
            ? LaterReportRevenue.MarkFirstFiledQuarters(rows, restated, facts)
            : rows;
    }
}
