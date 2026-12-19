#nullable enable

using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

public static partial class RevenueBreakdownResolver
{
    private const int MaxRenameComparisons = 200_000;

    private readonly record struct RenameScope(
        string IssuerId,
        string Axis,
        string Context,
        string Unit,
        RevenueBreakdownMeasure Measure,
        string Concept,
        string? ConceptNamespace
    );

    private sealed record RenameSource(
        RenameScope Scope,
        ParsedXbrlDimension[] Qualifiers,
        RevenueRenameObservation Evidence,
        bool HasResolvedFiling
    )
    {
        public IEnumerable<RevenueFilingIdentity.Identifier> CoFilingKeys()
        {
            if (Evidence.AccessionNumber is { } accession)
                yield return new(Scope.IssuerId, true, accession);

            // A coherent accession/document pair represents one filing.
            if (
                Evidence.DocumentId is { } document
                && (!HasResolvedFiling || Evidence.AccessionNumber is null)
            )
                yield return new(Scope.IssuerId, false, document);
        }
    }

    /// <summary>
    /// Analyzes possible renames using reconciled direct revenue for support and identifiable
    /// raw rows for conflicting evidence. Returns evidence without rewriting any source.
    /// </summary>
    public static IReadOnlyList<RevenueAxisRenameEvidence> AnalyzeMemberRenames(
        IEnumerable<DimensionalRevenueEvidence?> observations,
        IEnumerable<RevenueParentEvidence?> parents
    )
    {
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(parents);

        var direct = OrderDirect(observations);
        var totals = parents.ToArray();
        var reconciliation = Resolve(direct.Select(row => row.Evidence), totals);
        var support = new Dictionary<
            DimensionalRevenueEvidence,
            IReadOnlyList<RevenueParentEvidence>
        >(ReferenceEqualityComparer.Instance);
        foreach (var scheme in reconciliation.Schemes)
        {
            foreach (var member in scheme.Members)
                support.Add(member, scheme.Parents);
        }

        var filings = RevenueFilingIdentity.Build(
            direct
                .Select(row => row.Fact)
                .Concat(totals.Select(row => row?.Fact))
                .Where(fact => fact?.Measure == RevenueBreakdownMeasure.Revenue)
        );
        var documents = filings
            .Where(entry => !entry.Key.IsAccession && entry.Value.HasValue)
            .ToDictionary(entry => entry.Value!.Value, entry => entry.Key.Value);

        return ReadRenameSources(direct, filings, documents, support)
            .GroupBy(source => source.Scope)
            .Select(AnalyzeRenameScope)
            .ToArray();
    }

    private static IEnumerable<RenameSource> ReadRenameSources(
        IEnumerable<Occurrence<DimensionalRevenueEvidence>> inputs,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?> filings,
        Dictionary<RevenueFilingIdentity.Identifier, string> documents,
        Dictionary<DimensionalRevenueEvidence, IReadOnlyList<RevenueParentEvidence>> support
    )
    {
        foreach (var input in inputs)
        {
            if (
                input.Fact is not { Measure: RevenueBreakdownMeasure.Revenue } fact
                || !IsConcept(fact)
                || !RevenueFilingIdentity.IsToken(fact.Unit)
                || !TryReadDimensions(
                    fact.Dimensions,
                    input.Evidence!.DimensionIndex,
                    out var dimensions,
                    out var malformedMember,
                    crossCut: false
                )
                || malformedMember
            )
                continue;

            RevenueFilingIdentity.TryRead(fact, out var accession, out var document);
            if ((accession ?? document) is not { } id || !filings.TryGetValue(id, out var filing))
                continue;

            // A co-filing is identifiable even when the row lacks a usable start or precision.
            var axes = dimensions.Where(dimension => !IsQualifier(dimension)).ToArray();
            if (axes.Length != 1 || IsQualifierAxis(axes[0].Axis))
                continue;

            // Rejected links preserve only the IDs reported by the row and supply no proof.
            var accessionNumber = accession?.Value;
            var documentId = document?.Value;
            IReadOnlyList<RevenueParentEvidence> parents = [];
            if (filing is { } resolved)
            {
                accessionNumber = resolved.IsAccession ? resolved.Value : null;
                documentId = documents.GetValueOrDefault(resolved);
                parents = support.GetValueOrDefault(input.Evidence) ?? [];
            }

            var axis = axes[0];
            var qualifiers = dimensions.Where(IsQualifier).ToArray();
            yield return new(
                new(
                    id.Issuer,
                    axis.Axis,
                    ContextKey(qualifiers),
                    fact.Unit!,
                    fact.Measure,
                    fact.Concept!,
                    fact.ConceptNamespace
                ),
                qualifiers,
                new(input.Evidence, axis.Member, accessionNumber, documentId, parents),
                filing.HasValue
            );
        }
    }

    private static RevenueAxisRenameEvidence AnalyzeRenameScope(
        IGrouping<RenameScope, RenameSource> group
    )
    {
        var scope = group.Key;
        var qualifiers = group.First().Qualifiers;
        var observations = group.Select(source => source.Evidence).ToArray();
        var members = group
            .GroupBy(source => source.Evidence.Member, StringComparer.Ordinal)
            .OrderBy(member => member.Key, StringComparer.Ordinal)
            .ToArray();

        if (members.Length > XbrlMemberRenames.MaxMembers)
            return Result([], RevenueRenameAnalysisStatus.MemberLimitExceeded);

        var periods = members
            .Select(member =>
                member
                    .Select(source => source.Evidence)
                    .Where(row =>
                        row.Source.Fact.PeriodStart is { } start
                        && start != default
                        && start <= row.Source.Fact.PeriodEnd
                    )
                    .GroupBy(row =>
                        (Start: row.Source.Fact.PeriodStart!.Value, End: row.Source.Fact.PeriodEnd)
                    )
                    .ToDictionary(period => period.Key, period => period.ToArray())
            )
            .ToArray();
        var filings = members
            .Select(member =>
                member
                    .SelectMany(
                        source => source.CoFilingKeys(),
                        (source, key) => (Key: key, source.Evidence)
                    )
                    .GroupBy(row => row.Key, row => row.Evidence)
                    .ToDictionary(filing => filing.Key, filing => filing.ToArray())
            )
            .ToArray();

        var budget = MaxRenameComparisons;
        var components = Enumerable.Range(0, members.Length).ToArray();
        var pairs = new List<(int First, int Second, RevenueRenamePairEvidence Evidence)>();
        for (var i = 0; i < members.Length; i++)
        {
            for (var j = i + 1; j < members.Length; j++)
            {
                var overlaps = new List<RevenueRenameOverlap>();
                foreach (var (span, first) in periods[i])
                {
                    if (!periods[j].TryGetValue(span, out var second))
                        continue;

                    var comparison = CompareRenamePeriod(first, second, ref budget);
                    if (comparison is not { } result)
                        return Result([], RevenueRenameAnalysisStatus.ComparisonLimitExceeded);

                    overlaps.Add(
                        new(span.Start, span.End, first, second, result.Match, result.Conflict)
                    );
                }

                var coFilings = filings[i]
                    .Where(filing => filings[j].ContainsKey(filing.Key))
                    .Select(filing => new RevenueRenameCoFiling(
                        filing.Value,
                        filings[j][filing.Key]
                    ))
                    .ToArray();
                var decision = RevenueRenameDecision.InsufficientEvidence;
                if (coFilings.Length > 0 || overlaps.Any(overlap => overlap.HasContradiction))
                {
                    decision = RevenueRenameDecision.ConflictingEvidence;
                }
                else if (
                    overlaps.Count(overlap => overlap.HasPositiveMatch)
                    >= XbrlMemberRenames.MinimumOverlappingPeriods
                )
                {
                    decision = RevenueRenameDecision.Accepted;
                    var replaced = components[j];
                    for (var k = 0; k < components.Length; k++)
                    {
                        if (components[k] == replaced)
                            components[k] = components[i];
                    }
                }

                var evidence = new RevenueRenamePairEvidence(
                    members[i].Key,
                    members[j].Key,
                    overlaps,
                    coFilings,
                    decision
                );
                pairs.Add((i, j, evidence));
            }
        }

        // A veto between any two members in a proven component invalidates all its links.
        var blocked = pairs
            .Where(pair =>
                pair.Evidence.Decision == RevenueRenameDecision.ConflictingEvidence
                && components[pair.First] == components[pair.Second]
            )
            .Select(pair => components[pair.First])
            .ToHashSet();
        var representatives = Enumerable
            .Range(0, members.Length)
            .GroupBy(index => components[index])
            .Where(component => component.Count() > 1 && !blocked.Contains(component.Key))
            .ToDictionary(
                component => component.Key,
                component =>
                    component
                        .SelectMany(index => members[index])
                        .Select(source => source.Evidence)
                        .Where(row => row.Parents.Count > 0)
                        .OrderByDescending(row => row.Source.Fact.FiledDate)
                        .ThenByDescending(row => row.Source.Fact.PeriodEnd)
                        .ThenBy(row => row.Member, StringComparer.Ordinal)
                        .First()
                        .Member
            );

        return Result(
            pairs
                .Select(pair =>
                {
                    var (first, _, evidence) = pair;
                    if (evidence.Decision != RevenueRenameDecision.Accepted)
                        return evidence;

                    return blocked.Contains(components[first])
                        ? evidence with
                        {
                            Decision = RevenueRenameDecision.BlockedByConflict,
                        }
                        : evidence with
                        {
                            Representative = representatives[components[first]],
                        };
                })
                .ToArray(),
            RevenueRenameAnalysisStatus.Complete
        );

        RevenueAxisRenameEvidence Result(
            IReadOnlyList<RevenueRenamePairEvidence> pairs,
            RevenueRenameAnalysisStatus status
        ) =>
            new(
                scope.IssuerId,
                scope.Axis,
                qualifiers,
                scope.Unit,
                scope.Measure,
                scope.Concept,
                scope.ConceptNamespace,
                observations,
                pairs,
                status
            );
    }

    private static (bool Match, bool Conflict)? CompareRenamePeriod(
        RevenueRenameObservation[] first,
        RevenueRenameObservation[] second,
        ref int budget
    )
    {
        var match = false;
        var conflict = false;
        foreach (var left in first)
        {
            foreach (var right in second)
            {
                if (budget-- == 0)
                    return null;

                if (left.Source.Fact.Value != right.Source.Fact.Value)
                    conflict = true;
                else if (
                    left.Source.Fact.Value > 0m
                    && left.Parents.Count > 0
                    && right.Parents.Count > 0
                    && (
                        UnequalKnownIds(left.AccessionNumber, right.AccessionNumber)
                        || UnequalKnownIds(left.DocumentId, right.DocumentId)
                    )
                )
                    match = true;

                if (match && conflict)
                    return (true, true);
            }
        }
        return (match, conflict);
    }

    private static bool UnequalKnownIds(string? first, string? second) =>
        first is not null && second is not null && first != second;
}
