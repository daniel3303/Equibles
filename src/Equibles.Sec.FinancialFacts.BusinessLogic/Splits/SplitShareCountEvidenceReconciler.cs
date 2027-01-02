using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// Recurring reconciliation: judges every captured split against the issuer's cover-page share
/// counts (<see cref="SplitShareCountEvidence"/>) and its restated per-share figures
/// (<see cref="SplitPerShareEvidence"/>), so a late filing or a revised ratio converges on the next pass.
/// </summary>
[Service]
public class SplitShareCountEvidenceReconciler
{
    private const int IssuerBatchSize = 500;
    private const string SharesUnit = "shares";

    private readonly StockSplitRepository _splitRepository;
    private readonly FinancialFactRepository _factRepository;
    private readonly FinancialConceptRepository _conceptRepository;
    private readonly PerShareComparativeReader _perShareReader;

    public SplitShareCountEvidenceReconciler(
        StockSplitRepository splitRepository,
        FinancialFactRepository factRepository,
        FinancialConceptRepository conceptRepository,
        PerShareComparativeReader perShareReader
    )
    {
        _splitRepository = splitRepository;
        _factRepository = factRepository;
        _conceptRepository = conceptRepository;
        _perShareReader = perShareReader;
    }

    /// <summary>Judges every issuer in id order; an issuer the database refuses is reported, not fatal.</summary>
    public Task<SplitShareCountEvidencePass> Reconcile(CancellationToken cancellationToken) =>
        Reconcile(null, cancellationToken);

    public async Task<SplitShareCountEvidencePass> Reconcile(
        Func<CancellationToken, ValueTask<IDisposable>> acquireBatch,
        CancellationToken cancellationToken
    )
    {
        var conceptIds = await CoverPageConceptIds(cancellationToken);
        var perShareConceptIds = await _perShareReader.ConceptIds(cancellationToken);
        var issuerIds = await _splitRepository
            .GetAll()
            .Select(split => split.EquityIssuerId)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(cancellationToken);
        var changed = 0;
        var failures = new List<(Guid IssuerId, Exception Error)>();
        foreach (var batch in issuerIds.Chunk(IssuerBatchSize))
        {
            using var permit =
                acquireBatch is null ? null : await acquireBatch(cancellationToken);
            var splits = await _splitRepository
                .GetAll()
                .AsNoTracking()
                .Where(split => batch.Contains(split.EquityIssuerId))
                .ToListAsync(cancellationToken);
            var counts = await CoverPageCounts(batch, conceptIds, cancellationToken);
            var perShareFigures = await _perShareReader.Read(
                batch,
                perShareConceptIds,
                cancellationToken
            );
            var now = DateTime.UtcNow;
            foreach (
                var issuerSplits in splits
                    .GroupBy(split => split.EquityIssuerId)
                    .OrderBy(group => group.Key)
            )
            {
                try
                {
                    changed += await Record(
                        issuerSplits.ToList(),
                        counts[issuerSplits.Key].ToList(),
                        perShareFigures[issuerSplits.Key].ToList(),
                        now,
                        cancellationToken
                    );
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // One row a database guard refuses must not leave every later issuer unjudged.
                    failures.Add((issuerSplits.Key, exception));
                }
            }
        }
        return new SplitShareCountEvidencePass(changed, failures);
    }

    // Each filing's cover-page count: its consolidated fact, or, when it states none, the sum of
    // its common classes on one class-of-stock axis, each class once. Multi-class issuers state
    // only the per-class counts; without their sum a spin-off factor at such an issuer has no
    // witness and restates its share counts as if it were a split. The counts stay as the cover pages state them: a
    // correction (OutsideOwnersShareCount) proven on one side of a split alone would pass for a move of the count.
    private async Task<ILookup<Guid, ShareCountObservation>> CoverPageCounts(
        Guid[] issuerIds,
        List<Guid> conceptIds,
        CancellationToken cancellationToken
    )
    {
        var consolidated = await _factRepository
            .GetConsolidatedByIssuerIds(issuerIds)
            .Where(fact => conceptIds.Contains(fact.FinancialConceptId) && fact.Unit == SharesUnit)
            .Select(fact => new
            {
                fact.EquityIssuerId,
                fact.PeriodEnd,
                fact.FiledDate,
                fact.AccessionNumber,
                fact.Value,
            })
            .ToListAsync(cancellationToken);
        var dimensionMembers = _factRepository.GetDimensionMembers();
        var perClass = await _factRepository
            .GetByIssuerIds(issuerIds)
            .Where(fact =>
                conceptIds.Contains(fact.FinancialConceptId)
                && fact.Unit == SharesUnit
                && fact.Value >= 0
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
                        fact.PeriodEnd,
                        fact.FiledDate,
                        fact.Form,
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
        var proven = await new NonCommonShareClassReader(_factRepository, _conceptRepository).Read(
            perClass.Select(fact => new NonCommonShareClassReader.ClassCount(
                new ShareReport(fact.EquityIssuerId, fact.FiledDate, fact.Form),
                fact.Member,
                fact.Value
            )),
            cancellationToken
        );
        // A class left out on one side of a split alone would pass for a move of the count.
        var notCommon = proven.InEveryReport(DateOnly.MaxValue);

        var statedTotals = consolidated
            .Select(fact => (fact.EquityIssuerId, fact.AccessionNumber, fact.PeriodEnd))
            .ToHashSet();
        var classSums = new List<(Guid EquityIssuerId, ShareCountObservation Count)>();
        foreach (
            var filing in perClass.GroupBy(fact =>
                (fact.EquityIssuerId, fact.AccessionNumber, fact.Axis)
            )
        )
        {
            var first = filing.First();
            var left = notCommon.In(
                new ShareReport(first.EquityIssuerId, first.FiledDate, first.Form)
            );
            var common = filing.Where(fact => !left.Contains(fact.Member)).ToList();
            if (common.Count == 0)
                continue;
            // The filing's latest date, under the rule every reader of these counts shares. A
            // filing that also states the consolidated count is already a witness through it.
            var asOf = common.Max(fact => fact.PeriodEnd);
            if (
                !ShareClassTotal.StatesEveryClassAt(
                    common.Select(fact => (fact.Member, fact.PeriodEnd)),
                    asOf
                )
                || statedTotals.Contains(
                    (filing.Key.EquityIssuerId, filing.Key.AccessionNumber, asOf)
                )
            )
                continue;
            var current = filing.Where(fact => fact.PeriodEnd == asOf).ToList();
            if (
                ShareClassTotal.Of(current.Select(fact => (fact.Member, fact.Value)), left)
                is not { } total
            )
                continue;
            classSums.Add(
                (
                    filing.Key.EquityIssuerId,
                    new ShareCountObservation(asOf, current.Max(fact => fact.FiledDate), total)
                )
            );
        }
        return consolidated
            .Select(fact =>
                (
                    fact.EquityIssuerId,
                    Count: new ShareCountObservation(fact.PeriodEnd, fact.FiledDate, fact.Value)
                )
            )
            .Concat(classSums)
            .ToLookup(entry => entry.EquityIssuerId, entry => entry.Count);
    }

    // The rows whose evidence of either kind changed.
    private async Task<int> Record(
        List<StockSplit> splits,
        List<ShareCountObservation> counts,
        List<PerShareComparative> perShareFigures,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        var changed = new HashSet<Guid>();
        var newCounts = SplitShareCountEvidence
            .Evaluate(splits, counts)
            .Where(verdict =>
                verdict.Evidence != verdict.Split.ShareCountEvidence
                || verdict.AsOf != verdict.Split.ShareCountEvidenceAsOf
            );
        foreach (var verdict in newCounts)
        {
            var written = await _splitRepository.SetShareCountEvidence(
                verdict.Split,
                verdict.Evidence,
                verdict.AsOf,
                now,
                cancellationToken
            );
            if (written > 0)
                changed.Add(verdict.Split.Id);
        }
        var newPerShare = SplitPerShareEvidence
            .Evaluate(splits, perShareFigures, counts)
            .Where(verdict =>
                verdict.Evidence != verdict.Split.PerShareEvidence
                || verdict.AsOf != verdict.Split.PerShareEvidenceAsOf
            );
        foreach (var verdict in newPerShare)
        {
            var written = await _splitRepository.SetPerShareEvidence(
                verdict.Split,
                verdict.Evidence,
                verdict.AsOf,
                now,
                cancellationToken
            );
            if (written > 0)
                changed.Add(verdict.Split.Id);
        }
        return changed.Count;
    }

    // The dei cover-page count: a literal count on its as-of date, never restated by the filer.
    private async Task<List<Guid>> CoverPageConceptIds(CancellationToken cancellationToken)
    {
        if (!FinancialConceptAliases.TryResolve("shares-outstanding", out var concepts))
            return [];
        var tags = concepts
            .Where(concept => concept.Taxonomy == FactTaxonomy.Dei)
            .Select(concept => concept.Tag)
            .ToList();
        return await _conceptRepository
            .GetMatching([FactTaxonomy.Dei], tags)
            .Select(concept => concept.Id)
            .ToListAsync(cancellationToken);
    }
}
