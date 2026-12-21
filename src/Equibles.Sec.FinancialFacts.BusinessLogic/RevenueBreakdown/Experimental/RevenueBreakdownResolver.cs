#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Xml;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

using static RevenueResolutionReason;

/// <summary>Resolves reported breakdowns into independently reconciled schemes.</summary>
public static partial class RevenueBreakdownResolver
{
    private sealed class Occurrence<T>(T? evidence, RevenueFactEvidence? fact)
        where T : class
    {
        public T? Evidence { get; } = evidence;

        public RevenueFactEvidence? Fact { get; } = fact;

        public RevenueResolutionReason? Reason { get; set; }
    }

    private readonly record struct ComparisonKey(
        RevenueFilingIdentity.Identifier Filing,
        DateOnly FiledDate,
        DateOnly Start,
        DateOnly End,
        string Unit,
        RevenueBreakdownMeasure Measure,
        string Concept,
        string? ConceptNamespace,
        string Context
    );

    private sealed record DirectObservation(
        Occurrence<DimensionalRevenueEvidence> Input,
        ComparisonKey Key,
        string Axis,
        string Member
    );

    private static readonly Comparer<IReadOnlyList<ParsedXbrlDimension>?> DimensionOrder =
        Comparer<IReadOnlyList<ParsedXbrlDimension>?>.Create(CompareDimensions);

    /// <summary>
    /// Resolves only complete, uniquely partitioned direct groups, preserving input occurrences
    /// and returning diagnostics for unused inputs. Inputs and parents can be in any order.
    /// </summary>
    public static RevenueBreakdownResolution Resolve(
        IEnumerable<DimensionalRevenueEvidence?> observations,
        IEnumerable<RevenueParentEvidence?> parents
    )
    {
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(parents);

        var direct = OrderDirect(observations);
        var totals = OrderParents(parents);
        var filings = RevenueFilingIdentity.Build(
            direct
                .Select(row => row.Fact)
                .Concat(totals.Select(row => row.Fact))
                .Where(fact => fact?.Measure == RevenueBreakdownMeasure.Revenue)
        );

        var groups = PrepareDirect(direct, filings).GroupBy(row => (Comparison: row.Key, row.Axis));
        var parentGroups = PrepareParents(totals, filings);
        var usedParents = new HashSet<Occurrence<RevenueParentEvidence>>();
        var schemes = new List<ResolvedRevenueScheme>();

        foreach (var group in groups)
        {
            var members = group.OrderBy(row => row.Member, StringComparer.Ordinal).ToArray();
            var (candidates, parentError) = parentGroups.TryGetValue(
                group.Key.Comparison,
                out var match
            )
                ? match
                : ([], MissingMatchingParent);
            var reason = DirectError(members) ?? parentError;

            if (reason is null)
            {
                var (masks, error) = RevenueCoverSearch.Find(
                    members.Select(row => row.Input.Fact!).ToArray(),
                    candidates[0].Fact!
                );
                reason = error;
                if (reason is null)
                {
                    var evidence = candidates.Select(candidate => candidate.Evidence!).ToArray();
                    schemes.AddRange(
                        masks.Select(mask => new ResolvedRevenueScheme(
                            group.Key.Axis,
                            MembersForMask(members, mask),
                            evidence
                        ))
                    );

                    usedParents.UnionWith(candidates);
                }
            }

            foreach (var member in members)
                member.Input.Reason ??= reason;
        }

        return new(
            schemes.ToArray(),
            direct
                .Where(row => row.Reason.HasValue)
                .Select(row => new RevenueEvidenceDiagnostic<DimensionalRevenueEvidence>(
                    row.Evidence,
                    row.Reason!.Value
                ))
                .ToArray(),
            totals
                .Where(parent => !usedParents.Contains(parent))
                .Select(parent => new RevenueEvidenceDiagnostic<RevenueParentEvidence>(
                    parent.Evidence,
                    parent.Reason ?? UnusedParent
                ))
                .ToArray()
        );
    }

    private static DimensionalRevenueEvidence[] MembersForMask(
        DirectObservation[] members,
        uint mask
    ) =>
        members
            .Where((_, i) => (mask & (1u << i)) != 0)
            .Select(row => row.Input.Evidence!)
            .ToArray();

    private static RevenueResolutionReason? DirectError(DirectObservation[] members)
    {
        if (
            members
                .Zip(members.Skip(1))
                .Any(p => p.First.Member == p.Second.Member && IsQName(p.First.Member))
        )
            return DuplicateMember;

        return members.Any(row => row.Input.Reason.HasValue) ? InvalidSibling : null;
    }

    private static Occurrence<DimensionalRevenueEvidence>[] OrderDirect(
        IEnumerable<DimensionalRevenueEvidence?> observations
    ) =>
        InEvidenceOrder(observations, row => row?.Fact)
            .ThenBy(row => row?.DimensionIndex)
            .ThenBy(row => row?.ConceptRank)
            .Select(row => new Occurrence<DimensionalRevenueEvidence>(row, row?.Fact))
            .ToArray();

    private static Occurrence<RevenueParentEvidence>[] OrderParents(
        IEnumerable<RevenueParentEvidence?> parents
    ) =>
        InEvidenceOrder(parents, parent => parent?.Fact)
            .ThenBy(parent => parent?.Scope)
            .Select(parent => new Occurrence<RevenueParentEvidence>(parent, parent?.Fact))
            .ToArray();

    private static IEnumerable<DirectObservation> PrepareDirect(
        IEnumerable<Occurrence<DimensionalRevenueEvidence>> inputs,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?> filings
    )
    {
        foreach (var input in inputs)
        {
            var selection = input.Evidence?.DimensionIndex ?? -1;
            if (!TryGetKey(input, filings, out var key, out var dimensions, selection))
                continue;

            var qualifiers = dimensions.Where(IsQualifier).ToArray();
            var axes = dimensions.Where(d => !IsQualifier(d)).ToArray();
            if (axes.Length != 1 || IsQualifierAxis(axes[0].Axis))
            {
                input.Reason = UnsupportedDirectContext;
                continue;
            }

            var axis = axes[0];
            var raw = input.Fact!.Dimensions!;
            if (selection < 0 || selection >= raw.Count || raw[selection].Axis != axis.Axis)
                input.Reason = InvalidDimensionSelection;

            // When the context identifies a sole breakdown axis, even a bad selection
            // prevents its siblings from appearing to form a complete group.
            var context = ContextKey(qualifiers);
            yield return new(input, key with { Context = context }, axis.Axis, axis.Member);
        }
    }

    private static Dictionary<
        ComparisonKey,
        (Occurrence<RevenueParentEvidence>[] Evidence, RevenueResolutionReason? Error)
    > PrepareParents(
        Occurrence<RevenueParentEvidence>[] totals,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?> filings
    ) => GroupParents(totals.Select(input => (Input: input, Key: PrepareParent(input, filings))));

    private static Dictionary<
        ComparisonKey,
        (Occurrence<RevenueParentEvidence>[] Evidence, RevenueResolutionReason? Error)
    > GroupParents(
        IEnumerable<(Occurrence<RevenueParentEvidence> Input, ComparisonKey? Key)> parents
    ) =>
        parents
            .Where(parent => parent.Key.HasValue)
            .GroupBy(parent => parent.Key!.Value)
            .ToDictionary(
                group => group.Key,
                group => EvaluateParents(group.Select(parent => parent.Input).ToArray())
            );

    private static ComparisonKey? PrepareParent(
        Occurrence<RevenueParentEvidence> input,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?> filings
    )
    {
        if (!TryGetKey(input, filings, out var key, out var dimensions))
            return null;

        var expectedScope =
            dimensions.Length == 0
                ? RevenueParentScope.Consolidated
                : RevenueParentScope.ScopedSubtotal;
        if (input.Evidence!.Scope != expectedScope)
        {
            input.Reason = InvalidEvidence;
            return null;
        }

        return key with
        {
            Context = ContextKey(dimensions),
        };
    }

    private static (
        Occurrence<RevenueParentEvidence>[] Evidence,
        RevenueResolutionReason? Error
    ) EvaluateParents(Occurrence<RevenueParentEvidence>[] parents)
    {
        if (parents.Any(p => p.Reason.HasValue))
            return (parents, InvalidMatchingParent);

        var first = parents[0].Fact!;
        if (parents.Any(p => p.Fact!.Value != first.Value || p.Fact.Decimals != first.Decimals))
        {
            foreach (var parent in parents)
                parent.Reason = ConflictingParents;

            return (parents, ConflictingParents);
        }

        return (parents, null);
    }

    private static bool TryGetKey<T>(
        Occurrence<T> input,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?>? filings,
        out ComparisonKey key,
        out ParsedXbrlDimension[] dimensions,
        int? directDimensionIndex = null,
        bool crossCut = false
    )
        where T : class
    {
        dimensions = [];
        if (!TryGetAnchor(input, filings, RevenueBreakdownMeasure.Revenue, out key))
            return false;

        if (
            !TryReadDimensions(
                input.Fact!.Dimensions,
                directDimensionIndex,
                out dimensions,
                out var malformedMember,
                crossCut
            )
        )
        {
            input.Reason ??= InvalidEvidence;
            return false;
        }

        ValidateFact(input, malformedMember, directDimensionIndex is null && !crossCut);
        return true;
    }

    private static bool TryGetAnchor<T>(
        Occurrence<T> input,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?>? filings,
        RevenueBreakdownMeasure measure,
        out ComparisonKey key
    )
        where T : class
    {
        key = default;
        var fact = input.Fact;
        if (fact is null)
        {
            input.Reason = InvalidEvidence;
            return false;
        }

        if (fact.Measure != measure)
        {
            input.Reason = UnsupportedMeasure;
            return false;
        }

        if (!TryGetFiling(input, filings, out var filing))
            return false;

        if (
            !IsConcept(fact)
            || !RevenueFilingIdentity.IsToken(fact.Unit)
            || !TryGetStart(fact, measure, out var start)
        )
        {
            input.Reason ??= InvalidEvidence;
            return false;
        }

        key = new(
            filing,
            fact.FiledDate,
            start,
            fact.PeriodEnd,
            fact.Unit!,
            fact.Measure,
            fact.Concept!,
            fact.ConceptNamespace,
            ""
        );
        return true;
    }

    // A point-in-time figure has no span: its end date alone places it, so its key's start stays
    // the default for every such fact. A flow keeps its reported, well-ordered start.
    private static bool TryGetStart(
        RevenueFactEvidence fact,
        RevenueBreakdownMeasure measure,
        out DateOnly start
    )
    {
        start = default;
        if (measure.IsPointInTime())
            return true;

        if (fact.PeriodStart is not { } reported || reported == default)
            return false;

        start = reported;
        return start <= fact.PeriodEnd;
    }

    private static void ValidateFact<T>(
        Occurrence<T> input,
        bool malformedContext = false,
        bool needsPositiveRevenue = false
    )
        where T : class
    {
        var fact = input.Fact!;
        if (
            malformedContext
            || string.IsNullOrWhiteSpace(fact.InputId)
            || fact.InputId.Any(char.IsControl)
        )
            input.Reason ??= InvalidEvidence;
        else if (
            fact.Measure == RevenueBreakdownMeasure.Revenue
            && (fact.Value < 0m || (fact.Value == 0m && needsPositiveRevenue))
        )
            input.Reason ??= NonPositiveRevenue;
        else if (fact.Decimals is null)
            input.Reason ??= MissingPrecision;
    }

    private static bool TryGetFiling<T>(
        Occurrence<T> input,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?>? filings,
        out RevenueFilingIdentity.Identifier filing
    )
        where T : class
    {
        filing = default;
        if (!RevenueFilingIdentity.TryRead(input.Fact!, out var accession, out var document))
            input.Reason = InvalidFilingIdentity;

        // A usable ID can identify the group an invalid occurrence blocks. Only
        // well-formed filing evidence contributes to the identity links.
        if ((accession ?? document) is not { } id)
            return false;

        if (filings is null)
        {
            filing = id;
            return true;
        }

        if (!filings.TryGetValue(id, out var candidate))
            return false;

        if (candidate is not { } resolved)
        {
            input.Reason ??= ConflictingFilingIdentity;
            return false;
        }

        filing = resolved;
        return true;
    }

    private static bool TryReadDimensions(
        IReadOnlyList<ParsedXbrlDimension>? raw,
        int? directDimensionIndex,
        out ParsedXbrlDimension[] dimensions,
        out bool malformedMember,
        bool crossCut
    )
    {
        dimensions = [];
        malformedMember = false;
        if (raw is null || raw.Any(d => d is null || !IsQName(d.Axis)))
            return false;

        dimensions = raw.OrderBy(d => d.Axis, StringComparer.Ordinal).ToArray();
        if (dimensions.Zip(dimensions.Skip(1)).Any(p => p.First.Axis == p.Second.Axis))
            return false;

        malformedMember = dimensions.Any(d => !IsQName(d.Member));
        if (!malformedMember || crossCut)
            return true;

        // The group is identifiable only when the selected axis and all residual pairs are known.
        return directDimensionIndex is { } index
            && index >= 0
            && index < raw.Count
            && !IsQualifierAxis(raw[index].Axis)
            && dimensions.All(d => d.Axis == raw[index].Axis || IsQualifier(d));
    }

    private static bool IsQualifierAxis(string axis) =>
        RevenueBreakdownCore.QualifierAxes.Contains(axis, StringComparer.Ordinal);

    private static bool IsQualifier(ParsedXbrlDimension dimension)
    {
        var index = Array.IndexOf(RevenueBreakdownCore.QualifierAxes, dimension.Axis);
        return index >= 0 && dimension.Member == RevenueBreakdownCore.QualifierMembers[index];
    }

    private static string ContextKey(IEnumerable<ParsedXbrlDimension> dimensions)
    {
        var key = new StringBuilder();
        foreach (var dimension in dimensions)
        {
            key.Append(dimension.Axis.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(dimension.Axis)
                .Append(dimension.Member.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(dimension.Member);
        }

        return key.ToString();
    }

    private static bool IsConcept(RevenueFactEvidence fact)
    {
        if (fact.ConceptNamespace is null)
            return IsQName(fact.Concept);

        return RevenueFilingIdentity.IsToken(fact.ConceptNamespace)
            && (IsQName(fact.Concept) || IsNcName(fact.Concept));
    }

    private static bool IsQName([NotNullWhen(true)] string? value)
    {
        var colon = value?.IndexOf(':') ?? -1;
        return colon > 0 && IsNcName(value![..colon]) && IsNcName(value[(colon + 1)..]);
    }

    private static bool IsNcName(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        try
        {
            XmlConvert.VerifyNCName(value);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static IOrderedEnumerable<T> InEvidenceOrder<T>(
        IEnumerable<T> inputs,
        Func<T, RevenueFactEvidence?> getFact
    ) =>
        inputs
            .OrderBy(x => x is not null)
            .ThenBy(x => getFact(x) is not null)
            .ThenBy(x => getFact(x)?.IssuerId, StringComparer.Ordinal)
            .ThenBy(x => getFact(x)?.AccessionNumber, StringComparer.Ordinal)
            .ThenBy(x => getFact(x)?.DocumentId, StringComparer.Ordinal)
            .ThenBy(x => getFact(x)?.FiledDate)
            .ThenBy(x => getFact(x)?.PeriodStart)
            .ThenBy(x => getFact(x)?.PeriodEnd)
            .ThenBy(x => getFact(x)?.Unit, StringComparer.Ordinal)
            .ThenBy(x => getFact(x)?.Measure)
            .ThenBy(x => getFact(x)?.Concept, StringComparer.Ordinal)
            .ThenBy(x => getFact(x)?.ConceptNamespace, StringComparer.Ordinal)
            .ThenBy(x => getFact(x)?.Dimensions, DimensionOrder)
            .ThenBy(x => getFact(x)?.InputId, StringComparer.Ordinal)
            .ThenBy(x => getFact(x)?.Value)
            .ThenBy(x => getFact(x)?.Decimals)
            .ThenBy(x => getFact(x)?.FiscalYear)
            .ThenBy(x => getFact(x)?.FiscalPeriod)
            .ThenBy(x => getFact(x) is { } fact ? decimal.GetBits(fact.Value)[3] : 0);

    private static int CompareDimensions(
        IReadOnlyList<ParsedXbrlDimension>? left,
        IReadOnlyList<ParsedXbrlDimension>? right
    )
    {
        if (left is null || right is null)
            return (left is not null).CompareTo(right is not null);

        for (var i = 0; i < Math.Min(left.Count, right.Count); i++)
        {
            var a = left[i];
            var b = right[i];
            var comparison = (a is not null).CompareTo(b is not null);
            if (comparison == 0)
                comparison = StringComparer.Ordinal.Compare(a?.Axis, b?.Axis);
            if (comparison == 0)
                comparison = StringComparer.Ordinal.Compare(a?.Member, b?.Member);
            if (comparison != 0)
                return comparison;
        }

        return left.Count.CompareTo(right.Count);
    }
}
