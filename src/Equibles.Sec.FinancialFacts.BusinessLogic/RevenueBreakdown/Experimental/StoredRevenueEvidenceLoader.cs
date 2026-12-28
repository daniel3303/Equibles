#nullable enable

using System.Text.Json;
using Equibles.Core.AutoWiring;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// Reads one company's stored revenue or signed segment facts as evidence for
/// <see cref="RevenueBreakdownResolver"/>. Revenue concepts come from the <c>revenue</c> alias on
/// every breakdown axis of <see cref="RevenueBreakdownCore"/>, as for the served breakdown; every
/// other <see cref="RevenueBreakdownMeasure"/> from its own <see cref="FinancialConceptAliases"/>
/// alias on the segment axes only. Every duration period is read with its exact span, not only
/// annual ones; a measure whose alias is point-in-time is read from its instant facts. A fact's
/// stored precision is passed through unchanged: a fact stored without one carries none, and the
/// resolver's own <see cref="RevenueResolutionReason.MissingPrecision"/> outcome stands.
/// Capital expenditures also read the segments a filing tags as payments for capital improvements,
/// under that tag and only where its cash-flow statement presents the tag as its one line of capital
/// expenditures (<see cref="AnchoredStandIns.CapitalImprovements"/>).
/// </summary>
[Service(ServiceLifetime.Scoped)]
public class StoredRevenueEvidenceLoader
{
    private readonly FinancialFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;

    public StoredRevenueEvidenceLoader(
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository
    )
    {
        _financialFactRepository = financialFactRepository;
        _financialConceptRepository = financialConceptRepository;
    }

    /// <summary>Loads the company's evidence and resolves it in one call.</summary>
    public async Task<RevenueBreakdownResolution> Resolve(
        Guid issuerId,
        CancellationToken cancellationToken = default
    )
    {
        var evidence = await Load(issuerId, cancellationToken);
        return RevenueBreakdownResolver.Resolve(evidence.Direct, evidence.Parents);
    }

    /// <summary>
    /// Loads the company's segment operating-income evidence and resolves it in one call. The
    /// evidence's reconciling lines stay out of the resolution.
    /// </summary>
    public Task<OperatingIncomeBreakdownResolution> ResolveOperatingIncome(
        Guid issuerId,
        CancellationToken cancellationToken = default
    ) => ResolveSigned(issuerId, RevenueBreakdownMeasure.OperatingIncome, cancellationToken);

    /// <summary>
    /// Loads the company's segment evidence of one signed <paramref name="measure"/> and resolves
    /// it in one call through <see cref="RevenueBreakdownResolver.ResolveSigned"/>. The evidence's
    /// reconciling lines stay out of the resolution.
    /// </summary>
    public async Task<OperatingIncomeBreakdownResolution> ResolveSigned(
        Guid issuerId,
        RevenueBreakdownMeasure measure,
        CancellationToken cancellationToken = default
    )
    {
        var evidence = await Load(issuerId, measure, cancellationToken);
        return RevenueBreakdownResolver.ResolveSigned(evidence.Direct, evidence.Parents, measure);
    }

    /// <summary>Loads the company's revenue evidence.</summary>
    public Task<StoredRevenueEvidence> Load(
        Guid issuerId,
        CancellationToken cancellationToken = default
    ) => Load(issuerId, RevenueBreakdownMeasure.Revenue, cancellationToken);

    /// <summary>
    /// Each stored fact of <paramref name="measure"/> on exactly one breakdown axis (beside the
    /// operating-segments qualifier) as direct evidence, each on two as a cross-cut the resolver
    /// may derive members from, each consolidated or qualifier-only fact as a parent, and each
    /// fact a consolidation-items member other than that qualifier marks as a reconciling line.
    /// For operating income, the segment cuts of a consolidated total the repository withholds
    /// leave with it.
    /// </summary>
    public async Task<StoredRevenueEvidence> Load(
        Guid issuerId,
        RevenueBreakdownMeasure measure,
        CancellationToken cancellationToken = default
    )
    {
        var alias = measure.Alias();
        var axes =
            measure == RevenueBreakdownMeasure.Revenue
                ? RevenueBreakdownCore.AllAxes
                : RevenueBreakdownCore.SegmentAxes;
        var periodType = measure.IsPointInTime() ? FactPeriodType.Instant : FactPeriodType.Duration;
        if (!FinancialConceptAliases.TryResolve(alias, out var conceptRefs))
            return new([], [], [], []);

        var taxonomies = conceptRefs.Select(r => r.Taxonomy).Distinct().ToList();
        var tags = conceptRefs.Select(r => r.Tag).ToList();
        var rankByPair = new Dictionary<(FactTaxonomy, string), int>();
        for (var i = 0; i < conceptRefs.Count; i++)
            rankByPair.TryAdd((conceptRefs[i].Taxonomy, conceptRefs[i].Tag), i);
        var concepts = (
            await _financialConceptRepository
                .GetMatching(taxonomies, tags)
                .Select(c => new
                {
                    c.Id,
                    c.Taxonomy,
                    c.Tag,
                })
                .ToListAsync(cancellationToken)
        ).Where(c => rankByPair.ContainsKey((c.Taxonomy, c.Tag))).ToDictionary(c => c.Id, c => (Name: QualifiedName(c.Taxonomy, c.Tag), Rank: rankByPair[(c.Taxonomy, c.Tag)]));
        var (improvementIds, presentedSpans) =
            measure == RevenueBreakdownMeasure.CapitalExpenditures
                ? await LoadPresentedImprovements(issuerId, cancellationToken)
                : (new Dictionary<Guid, string>(), new HashSet<FilingSpan>());
        foreach (var (id, tag) in improvementIds)
            concepts.TryAdd(id, (QualifiedName(FactTaxonomy.UsGaap, tag), conceptRefs.Count));
        if (concepts.Count == 0)
            return new([], [], [], []);

        var conceptIds = concepts.Keys.ToList();
        var qualifierAxes = RevenueBreakdownCore.QualifierAxes;
        var qualifierMembers = RevenueBreakdownCore.QualifierMembers;
        var members = _financialFactRepository.GetDimensionMembers();

        var dimensional = await _financialFactRepository
            .GetByIssuerId(issuerId)
            .AsNoTracking()
            .Where(f =>
                conceptIds.Contains(f.FinancialConceptId)
                && f.PeriodType == periodType
                && f.DimensionsKey != ""
                && members.Count(d => d.DimensionSetKey == f.DimensionsKey && axes.Contains(d.Axis))
                    <= 2
                && members
                    .Where(d => d.DimensionSetKey == f.DimensionsKey)
                    .All(d => axes.Contains(d.Axis) || qualifierAxes.Contains(d.Axis))
            )
            .ToListAsync(cancellationToken);
        if (measure == RevenueBreakdownMeasure.OperatingIncome)
        {
            // The statements' gate: a segment must never stand in for a refused total.
            var withheldIds = (
                await _financialFactRepository
                    .GetOperatingIncomeMistagIds(issuerId)
                    .ToListAsync(cancellationToken)
            ).ToHashSet();
            var withheld = await _financialFactRepository
                .GetByIssuerId(issuerId)
                .AsNoTracking()
                .Where(f => withheldIds.Contains(f.Id))
                .ToListAsync(cancellationToken);
            dimensional = FinancialFactRepository.WithoutWithheld(
                withheld.Concat(dimensional),
                withheldIds
            );
        }
        var consolidated = await _financialFactRepository
            .GetConsolidatedByIssuerId(issuerId)
            .AsNoTracking()
            .Where(f => conceptIds.Contains(f.FinancialConceptId) && f.PeriodType == periodType)
            .ToListAsync(cancellationToken);

        var keys = dimensional.Select(f => f.DimensionsKey).Distinct().ToList();
        // A stored set keeps no source order, so pairs come in the axis order its key hashes.
        var dimensionsByKey = (
            await members
                .Where(d => keys.Contains(d.DimensionSetKey))
                .Select(d => new
                {
                    d.DimensionSetKey,
                    d.Axis,
                    d.Member,
                })
                .ToListAsync(cancellationToken)
        ).GroupBy(d => d.DimensionSetKey).ToDictionary(g => g.Key, g => (IReadOnlyList<ParsedXbrlDimension>)g.OrderBy(d => d.Axis, StringComparer.Ordinal).Select(d => new ParsedXbrlDimension { Axis = d.Axis, Member = d.Member }).ToArray());

        var direct = new List<DimensionalRevenueEvidence>();
        var crossCuts = new List<CrossCutRevenueEvidence>();
        var reconcilingLines = new List<StoredReconcilingLine>();
        var parents = consolidated
            .Select(f => new RevenueParentEvidence(
                ToEvidence(f, concepts[f.FinancialConceptId].Name, measure, []),
                RevenueParentScope.Consolidated
            )
            {
                ConceptRank = concepts[f.FinancialConceptId].Rank,
            })
            .ToList();
        foreach (var fact in dimensional)
        {
            // A set without its pairs is unknown context: the resolver refuses it as such.
            var dimensions = dimensionsByKey.GetValueOrDefault(fact.DimensionsKey);
            var (name, rank) = concepts[fact.FinancialConceptId];
            var evidence = ToEvidence(fact, name, measure, dimensions);
            // A consolidation-items member other than the operating-segments qualifier marks a
            // corporate or elimination line, the one the served breakdown also excludes.
            var reconciling = dimensions?.FirstOrDefault(d =>
                qualifierAxes.Contains(d.Axis) && !qualifierMembers.Contains(d.Member)
            );
            var indices = (dimensions ?? [])
                .Select((d, i) => (d.Axis, Index: i))
                .Where(d => axes.Contains(d.Axis))
                .Select(d => d.Index)
                .ToArray();
            if (reconciling is not null)
                reconcilingLines.Add(new(evidence, reconciling.Axis, reconciling.Member));
            else if (indices.Length == 2)
                crossCuts.Add(new CrossCutRevenueEvidence(evidence, indices[0], indices[1], rank));
            else if (indices.Length == 1)
                direct.Add(new DimensionalRevenueEvidence(evidence, indices[0], rank));
            else
                parents.Add(new RevenueParentEvidence(evidence, RevenueParentScope.ScopedSubtotal));
        }

        if (improvementIds.Count > 0)
        {
            var improvementNames = improvementIds.Keys.Select(id => concepts[id].Name).ToHashSet();
            bool IsImprovement(RevenueFactEvidence fact) => improvementNames.Contains(fact.Concept);
            // The resolver never compares the two tags, but a caller can read a parent by its filing and dates alone.
            // So where the alias's own tags form a segment group, in any unit, no total on another tag joins it.
            var aliasGroupSpans = direct
                .Where(d =>
                    !IsImprovement(d.Fact) && RevenueBreakdownResolver.JoinsSignedGroup(d, measure)
                )
                .Select(d => (d.Fact.AccessionNumber, d.Fact.PeriodStart, d.Fact.PeriodEnd))
                .ToHashSet();
            // Only a segment cut of the tag has a use for its total.
            var cutSpans = direct
                .Select(d => d.Fact)
                .Concat(crossCuts.Select(c => c.Fact))
                .Concat(reconcilingLines.Select(l => l.Fact))
                .Where(f =>
                    IsImprovement(f)
                    && f.Dimensions!.Any(d => axes.Contains(d.Axis))
                    && !aliasGroupSpans.Contains((f.AccessionNumber, f.PeriodStart, f.PeriodEnd))
                )
                .Select(FilingSpan.Of)
                .ToHashSet();
            presentedSpans.IntersectWith(cutSpans);
            bool IsRefused(RevenueFactEvidence fact) =>
                IsImprovement(fact) && !presentedSpans.Contains(FilingSpan.Of(fact));
            direct.RemoveAll(d => IsRefused(d.Fact));
            crossCuts.RemoveAll(c => IsRefused(c.Fact));
            parents.RemoveAll(p => IsRefused(p.Fact));
            reconcilingLines.RemoveAll(l => IsRefused(l.Fact));
        }

        return new(direct, crossCuts, parents, reconcilingLines);
    }

    // The filing, span and unit a figure is stated for.
    private readonly record struct FilingSpan(
        string? AccessionNumber,
        DateOnly? PeriodStart,
        DateOnly PeriodEnd,
        string? Unit
    )
    {
        public static FilingSpan Of(FinancialFact fact) =>
            new(fact.AccessionNumber, fact.PeriodStart, fact.PeriodEnd, fact.Unit);

        public static FilingSpan Of(RevenueFactEvidence fact) =>
            new(fact.AccessionNumber, fact.PeriodStart, fact.PeriodEnd, fact.Unit);
    }

    // The capital improvements tag's stored concept, and the spans the statements' own stand-in proves it for, each
    // stated by a column of its filing's statement. The stand-in is a copy without its fact's id or sign, so it only
    // names the spans: the evidence is the stored facts.
    private async Task<(
        Dictionary<Guid, string> Concepts,
        HashSet<FilingSpan> Spans
    )> LoadPresentedImprovements(Guid issuerId, CancellationToken cancellationToken)
    {
        var standIn = AnchoredStandIns.CapitalImprovements;
        var history = await AnchoredStandInFacts.Load(
            standIn,
            _financialFactRepository,
            _financialConceptRepository,
            // Read only by a definition with anchors, which this one has not.
            financialConceptAnchorRepository: null,
            [issuerId],
            cancellationToken
        );
        if (history.StandIns.Count == 0)
            return (new Dictionary<Guid, string>(), []);
        var tag = standIn.Presented.Tags.Single();
        var byFiling = history.StandIns.ToLookup(f => f.AccessionNumber);
        var accessions = byFiling.Select(g => g.Key).ToList();
        var statements = await _financialFactRepository
            .GetReportedStatements()
            .OfTheCompany()
            .Where(s =>
                s.EquityIssuerId == issuerId
                && s.Kind == standIn.Presented.Kind
                && !s.IsParenthetical
                && accessions.Contains(s.AccessionNumber)
            )
            .Select(s => new { s.AccessionNumber, s.Payload })
            .ToListAsync(cancellationToken);
        var spans = statements
            .Where(s => !string.IsNullOrEmpty(s.Payload))
            .SelectMany(s =>
                StatementColumnProof.StatedIn(
                    JsonSerializer.Deserialize<ReportedStatementPayload>(s.Payload)!,
                    tag,
                    [.. byFiling[s.AccessionNumber]]
                )
            )
            .Select(FilingSpan.Of)
            .ToHashSet();
        var concepts = await _financialConceptRepository.Resolve(
            [FactTaxonomy.UsGaap],
            [tag],
            cancellationToken
        );
        return (concepts.ToDictionary(c => c.Id, c => c.Tag), spans);
    }

    private static RevenueFactEvidence ToEvidence(
        FinancialFact fact,
        string? concept,
        RevenueBreakdownMeasure measure,
        IReadOnlyList<ParsedXbrlDimension>? dimensions
    ) =>
        new(
            InputId: fact.Id.ToString(),
            IssuerId: fact.EquityIssuerId.ToString(),
            Concept: concept,
            Measure: measure,
            Dimensions: dimensions,
            Unit: fact.Unit,
            Value: fact.Value,
            PeriodEnd: fact.PeriodEnd,
            FiledDate: fact.FiledDate,
            AccessionNumber: fact.AccessionNumber,
            DocumentId: fact.DocumentId?.ToString(),
            // Storage keeps an instant's start equal to its end; an instant has no start.
            PeriodStart: fact.PeriodType == FactPeriodType.Instant ? null : fact.PeriodStart,
            FiscalYear: fact.FiscalYear,
            FiscalPeriod: fact.FiscalPeriod,
            // Never inferred: an unknown precision stays unknown.
            Decimals: fact.Decimals
        );

    // The concept as a taxonomy-qualified name. A filer-extension tag is already one; a
    // taxonomy with no known prefix yields null, which the resolver refuses as invalid evidence.
    private static string? QualifiedName(FactTaxonomy taxonomy, string tag) =>
        taxonomy switch
        {
            FactTaxonomy.UsGaap => "us-gaap:" + tag,
            FactTaxonomy.IfrsFull => "ifrs-full:" + tag,
            FactTaxonomy.Srt => "srt:" + tag,
            FactTaxonomy.Dei => "dei:" + tag,
            FactTaxonomy.Invest => "invest:" + tag,
            FactTaxonomy.Custom => tag,
            _ => null,
        };
}
