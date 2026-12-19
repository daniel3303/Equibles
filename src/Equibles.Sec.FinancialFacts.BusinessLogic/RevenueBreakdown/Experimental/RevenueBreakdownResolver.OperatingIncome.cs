#nullable enable

using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

using static RevenueResolutionReason;

public static partial class RevenueBreakdownResolver
{
    /// <summary>
    /// Resolves reported operating-segment income against an explicit compatible subtotal.
    /// A consolidated comparison is optional and its difference stays outside the schemes.
    /// </summary>
    public static OperatingIncomeBreakdownResolution ResolveOperatingIncome(
        IEnumerable<DimensionalRevenueEvidence?> observations,
        IEnumerable<RevenueParentEvidence?> parents
    )
    {
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(parents);

        var direct = OrderDirect(observations);
        var totals = OrderParents(parents);
        var rows = direct
            .Select(PrepareOperatingIncomeDirect)
            .OfType<DirectObservation>()
            .ToArray();
        var preparedParents = totals
            .Select(input => (Input: input, Key: PrepareOperatingIncomeParent(input)))
            .Where(parent => parent.Key.HasValue)
            .ToArray();
        var subtotals = preparedParents
            .Where(parent => parent.Input.Evidence!.Scope == RevenueParentScope.ScopedSubtotal)
            .ToArray();
        var consolidated = preparedParents
            .Where(parent => parent.Input.Evidence!.Scope == RevenueParentScope.Consolidated)
            .ToArray();

        var subtotalFacts = rows
            .Select(row => row.Input.Fact)
            .Concat(subtotals.Select(parent => parent.Input.Fact));
        var comparisonFilings = RevenueFilingIdentity.Build(
            subtotalFacts.Concat(
                consolidated.Where(parent => parent.Input.Reason is null).Select(p => p.Input.Fact)
            )
        );

        // A coherent supplemental link groups the known IDs before cover search.
        // Conflicting links leave the independently established subtotal matches available.
        var subtotalFilings = RevenueFilingIdentity
            .Build(subtotalFacts)
            .ToDictionary(entry => entry.Key, entry => comparisonFilings[entry.Key] ?? entry.Value);
        var subtotalGroups = GroupParents(
            subtotals.Select(p => (p.Input, LinkKey(p.Input, p.Key!.Value, subtotalFilings)))
        );
        var consolidatedGroups = GroupParents(
            consolidated.Select(p => (p.Input, LinkKey(p.Input, p.Key!.Value, comparisonFilings)))
        );
        var groups = rows.Select(row =>
            {
                var key = LinkKey(row.Input, row.Key, subtotalFilings);
                return key is { } linked ? row with { Key = linked } : null;
            })
            .OfType<DirectObservation>()
            .GroupBy(row => (Comparison: row.Key, row.Axis));

        var usedDirect = new HashSet<Occurrence<DimensionalRevenueEvidence>>();
        var usedParents = new HashSet<Occurrence<RevenueParentEvidence>>();
        var resolved = new List<ResolvedOperatingIncomeGroup>();

        foreach (var group in groups)
        {
            var members = group.OrderBy(row => row.Member, StringComparer.Ordinal).ToArray();
            var (candidates, parentError) = subtotalGroups.TryGetValue(
                group.Key.Comparison,
                out var match
            )
                ? match
                : ([], MissingMatchingParent);
            var reason = DirectError(members) ?? parentError;
            if (reason is null)
            {
                var subtotal = candidates[0].Fact!;
                var (masks, error) = RevenueCoverSearch.Find(
                    members.Select(row => row.Input.Fact!).ToArray(),
                    subtotal
                );
                reason = error;
                if (reason is null)
                {
                    var (comparison, comparisonError) = FindComparison(group.Key.Comparison);
                    decimal? unallocated = null;
                    if (comparison.Length > 0)
                    {
                        if (
                            RevenueCoverSearch.TryDifference(
                                comparison[0].Fact!.Value,
                                subtotal.Value,
                                out var value
                            )
                        )
                            unallocated = value;
                        else
                            comparisonError = UnrepresentableUnallocatedAmount;
                    }

                    resolved.Add(
                        new(
                            group.Key.Axis,
                            masks.Select(mask => MembersForMask(members, mask)).ToArray(),
                            candidates.Select(parent => parent.Evidence!).ToArray(),
                            comparison.Select(parent => parent.Evidence!).ToArray(),
                            unallocated,
                            comparisonError
                        )
                    );
                    usedDirect.UnionWith(members.Select(row => row.Input));
                    usedParents.UnionWith(candidates);
                    usedParents.UnionWith(comparison);
                }
            }

            foreach (var member in members)
                member.Input.Reason ??= reason;
        }

        return new(
            resolved.ToArray(),
            Diagnostics(direct, usedDirect, InvalidEvidence),
            Diagnostics(totals, usedParents, UnusedParent)
        );

        (
            Occurrence<RevenueParentEvidence>[] Evidence,
            RevenueResolutionReason? Error
        ) FindComparison(ComparisonKey key)
        {
            if (
                !comparisonFilings.TryGetValue(key.Filing, out var comparisonFiling)
                || comparisonFiling is not { } filing
            )
                return ([], InvalidMatchingConsolidated);

            var comparisonKey = key with { Filing = filing, Context = "" };
            if (!consolidatedGroups.TryGetValue(comparisonKey, out var match))
                return ([], MissingMatchingConsolidated);

            return match.Error switch
            {
                null => match,
                InvalidMatchingParent => ([], InvalidMatchingConsolidated),
                _ => ([], match.Error),
            };
        }
    }

    private static DirectObservation? PrepareOperatingIncomeDirect(
        Occurrence<DimensionalRevenueEvidence> input
    )
    {
        if (!TryGetAnchor(input, null, RevenueBreakdownMeasure.OperatingIncome, out var key))
            return null;

        var raw = input.Fact!.Dimensions;
        if (raw is null || raw.Any(d => d is null || !IsQName(d.Axis)))
        {
            input.Reason ??= InvalidEvidence;
            return null;
        }

        var qualifier = raw.FirstOrDefault(d => SegmentAxisForQualifier(d) is not null);
        var axis = qualifier is null ? null : SegmentAxisForQualifier(qualifier);
        var segment = raw.FirstOrDefault(d => d.Axis == axis);
        if (
            qualifier is null
            || segment is null
            || raw.Any(d =>
                d.Axis != segment.Axis && (d.Axis != qualifier.Axis || d.Member != qualifier.Member)
            )
        )
        {
            input.Reason ??= UnsupportedDirectContext;
            return null;
        }

        // A repeated axis still identifies this group when every raw pair belongs to
        // the same segment axis or operating qualifier. It cannot supply a valid member.
        ValidateFact(input, raw.Count != 2 || !IsQName(segment.Member));
        var selection = input.Evidence!.DimensionIndex;
        if (selection < 0 || selection >= raw.Count || raw[selection].Axis != segment.Axis)
            input.Reason ??= InvalidDimensionSelection;

        return new(
            input,
            key with
            {
                Context = ContextKey([qualifier]),
            },
            segment.Axis,
            segment.Member
        );
    }

    private static ComparisonKey? PrepareOperatingIncomeParent(
        Occurrence<RevenueParentEvidence> input
    )
    {
        if (!TryGetAnchor(input, null, RevenueBreakdownMeasure.OperatingIncome, out var key))
            return null;

        var raw = input.Fact!.Dimensions;
        if (input.Evidence!.Scope == RevenueParentScope.Consolidated)
        {
            ValidateFact(input, raw is not { Count: 0 });
            return key;
        }

        if (
            input.Evidence.Scope != RevenueParentScope.ScopedSubtotal
            || raw is not { Count: > 0 }
            || raw[0] is not { } qualifier
            || SegmentAxisForQualifier(qualifier) is null
            || raw.Any(d => d is null || d.Axis != qualifier.Axis || d.Member != qualifier.Member)
        )
        {
            input.Reason ??= InvalidEvidence;
            return null;
        }

        ValidateFact(input, raw.Count != 1);
        return key with { Context = ContextKey([qualifier]) };
    }

    private static ComparisonKey? LinkKey<T>(
        Occurrence<T> input,
        ComparisonKey key,
        Dictionary<RevenueFilingIdentity.Identifier, RevenueFilingIdentity.Identifier?> filings
    )
        where T : class =>
        TryGetFiling(input, filings, out var filing) ? key with { Filing = filing } : null;

    private static string? SegmentAxisForQualifier(ParsedXbrlDimension dimension) =>
        (dimension.Axis, dimension.Member) switch
        {
            (
                RevenueBreakdownCore.ConsolidationItemsAxis,
                RevenueBreakdownCore.OperatingSegmentsMember
            ) => "us-gaap:StatementBusinessSegmentsAxis",
            ("ifrs-full:SegmentConsolidationItemsAxis", "ifrs-full:OperatingSegmentsMember")
                => "ifrs-full:SegmentsAxis",
            _ => null,
        };
}
