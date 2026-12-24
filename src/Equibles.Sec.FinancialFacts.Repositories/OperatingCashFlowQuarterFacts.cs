using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// One period of the operating cash flow line for a reader that loads that period alone. The first
/// quarter that contradicts a repeated half-year lies outside the period, so each issuer's history
/// is loaded and the comparison withholds what the fact history withholds
/// (<see cref="OperatingCashFlowQuarterEvidence"/>).
/// </summary>
public static class OperatingCashFlowQuarterFacts
{
    public static async Task<List<FinancialFact>> WithoutRefused(
        FinancialFactRepository financialFactRepository,
        IReadOnlyCollection<Guid> issuerIds,
        IReadOnlyList<FinancialConceptAliases.ConceptRef> conceptRefs,
        SecFiscalPeriod period,
        List<FinancialFact> facts,
        CancellationToken cancellationToken = default
    )
    {
        if (
            period != SecFiscalPeriod.Q2
            || facts.Count == 0
            || !conceptRefs.All(c => OperatingCashFlowQuarterEvidence.IsConcept(c.Taxonomy, c.Tag))
        )
            return facts;

        var conceptIds = facts.Select(f => f.FinancialConceptId).ToHashSet();
        var history = await financialFactRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && (f.FiscalPeriod == SecFiscalPeriod.Q1 || f.FiscalPeriod == SecFiscalPeriod.Q2)
            )
            .ToListAsync(cancellationToken);
        return OperatingCashFlowQuarterEvidence
            .Read(history, conceptIds)
            .WithoutRefused(facts)
            .ToList();
    }
}
