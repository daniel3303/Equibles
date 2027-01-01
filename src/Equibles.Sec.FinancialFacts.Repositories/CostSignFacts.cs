using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// The cost of revenue line read with the sign its filings prove (<see cref="CostSign"/>). One
/// loader for the statement tool, the stock tab and a host's own readers.
/// </summary>
public static class CostSignFacts
{
    /// <summary>
    /// One issuer's <paramref name="facts"/> with those of <paramref name="lineConceptIds"/> (the
    /// cost of revenue line) read by <see cref="CostSign.Read"/> against its whole history; every
    /// other fact passes through. Nothing is loaded unless a cost of the line is below zero.
    /// </summary>
    public static async Task<CostSign.Reading> Read(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        Guid issuerId,
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlySet<Guid> lineConceptIds,
        CancellationToken cancellationToken = default
    )
    {
        var line = facts.Where(f => lineConceptIds.Contains(f.FinancialConceptId)).ToList();
        if (!line.Any(CostSign.IsJudged))
            return CostSign.Unchanged(facts);

        var pairs = CostSign.EvidencePairs.ToHashSet();
        // Resolve returns the taxonomy x tag cross product; narrow to the exact pairs.
        var evidenceConcepts = (
            await financialConceptRepository.Resolve(
                pairs.Select(p => p.Taxonomy).Distinct().ToList(),
                pairs.Select(p => p.Tag).Distinct().ToList(),
                cancellationToken
            )
        )
            .Where(c => pairs.Contains((c.Taxonomy, c.Tag)))
            .ToDictionary(c => c.Id, c => (c.Taxonomy, c.Tag));
        var loadedIds = evidenceConcepts.Keys.Concat(lineConceptIds).ToList();
        var history = await financialFactRepository
            .GetConsolidatedByIssuerIds([issuerId])
            .Where(f => loadedIds.Contains(f.FinancialConceptId))
            .ToListAsync(cancellationToken);
        var reading = CostSign.Read(
            line,
            history,
            evidenceConcepts,
            [.. history.Where(f => lineConceptIds.Contains(f.FinancialConceptId))]
        );
        return reading with
        {
            Facts =
            [
                .. facts.Where(f => !lineConceptIds.Contains(f.FinancialConceptId)),
                .. reading.Facts,
            ],
        };
    }
}
