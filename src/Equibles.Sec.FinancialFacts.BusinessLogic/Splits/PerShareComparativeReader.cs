using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// Reads every filing's earnings per share for the split evidence: the consolidated figures, and
/// those of one share class, each filing as its own statement of the period.
/// </summary>
[Service]
public class PerShareComparativeReader
{
    // The whole-company concepts: a figure from continuing operations is restated for a disposal.
    private static readonly string[] EarningsPerShareAliases = ["eps-basic", "eps-diluted"];

    private readonly FinancialFactRepository _factRepository;
    private readonly FinancialConceptRepository _conceptRepository;

    public PerShareComparativeReader(
        FinancialFactRepository factRepository,
        FinancialConceptRepository conceptRepository
    )
    {
        _factRepository = factRepository;
        _conceptRepository = conceptRepository;
    }

    /// <summary>The stored concepts the evidence rests on; read once for a pass over many issuers.</summary>
    public async Task<List<Guid>> ConceptIds(CancellationToken cancellationToken)
    {
        var wanted = EarningsPerShareAliases
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var concepts)
                    ? concepts
                    : throw new InvalidOperationException($"Unknown per-share alias '{alias}'.")
            )
            .Select(concept => (concept.Taxonomy, concept.Tag))
            .ToHashSet();
        var stored = await _conceptRepository
            .GetMatching(
                wanted.Select(concept => concept.Taxonomy).Distinct().ToList(),
                wanted.Select(concept => concept.Tag).Distinct().ToList()
            )
            .Select(concept => new
            {
                concept.Id,
                concept.Taxonomy,
                concept.Tag,
            })
            .ToListAsync(cancellationToken);
        return stored
            .Where(concept => wanted.Contains((concept.Taxonomy, concept.Tag)))
            .Select(concept => concept.Id)
            .ToList();
    }

    public async Task<ILookup<Guid, PerShareComparative>> Read(
        Guid[] issuerIds,
        List<Guid> conceptIds,
        CancellationToken cancellationToken
    )
    {
        var consolidated = await _factRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(fact => conceptIds.Contains(fact.FinancialConceptId))
            .Select(fact => new
            {
                fact.EquityIssuerId,
                fact.FinancialConceptId,
                fact.Unit,
                fact.PeriodStart,
                fact.PeriodEnd,
                fact.FiledDate,
                fact.AccessionNumber,
                fact.Value,
            })
            .ToListAsync(cancellationToken);
        // A dual-class issuer may state earnings per share by class only; any other cut (a segment, a
        // pro forma, a prior-period adjustment) is another figure under the same concept. A figure per
        // depositary receipt is one too: beside the figure per share it would contradict every ratio change.
        var dimensionMembers = _factRepository.GetDimensionMembers();
        var perClass = await _factRepository
            .GetByIssuerIds(issuerIds)
            .Where(fact =>
                conceptIds.Contains(fact.FinancialConceptId)
                && fact.DimensionsKey != ""
                && dimensionMembers.Count(member => member.DimensionSetKey == fact.DimensionsKey)
                    == 1
            )
            .SelectMany(
                fact =>
                    dimensionMembers.Where(member => member.DimensionSetKey == fact.DimensionsKey),
                (fact, dimension) =>
                    new
                    {
                        fact.EquityIssuerId,
                        fact.FinancialConceptId,
                        fact.Unit,
                        fact.PeriodStart,
                        fact.PeriodEnd,
                        fact.FiledDate,
                        fact.AccessionNumber,
                        fact.Value,
                        dimension.Axis,
                        dimension.Member,
                    }
            )
            .Where(fact =>
                SharesOutstandingProvider.ClassOfStockAxes.Contains(fact.Axis)
                && !ShareClassTotal.ExcludedMembers.Contains(fact.Member)
            )
            .ToListAsync(cancellationToken);
        return consolidated
            .Select(fact =>
                (
                    fact.EquityIssuerId,
                    Figure: new PerShareComparative(
                        fact.FinancialConceptId,
                        fact.Unit,
                        "",
                        fact.PeriodStart,
                        fact.PeriodEnd,
                        fact.FiledDate,
                        fact.AccessionNumber,
                        fact.Value
                    )
                )
            )
            .Concat(
                perClass
                    .Where(fact => !ReceiptMember.Is(fact.Member))
                    .Select(fact =>
                        (
                            fact.EquityIssuerId,
                            Figure: new PerShareComparative(
                                fact.FinancialConceptId,
                                fact.Unit,
                                $"{fact.Axis}|{fact.Member}",
                                fact.PeriodStart,
                                fact.PeriodEnd,
                                fact.FiledDate,
                                fact.AccessionNumber,
                                fact.Value
                            )
                        )
                    )
            )
            .ToLookup(entry => entry.EquityIssuerId, entry => entry.Figure);
    }
}
