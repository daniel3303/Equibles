using System.Numerics;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

public static partial class RevenueBreakdownCore
{
    private static List<DimensionalRevenueRow> RepairFilingOverlaps(
        IEnumerable<DimensionalRevenueRow> facts,
        List<DimensionalRevenueRow> selected,
        RevenueBreakdownTotals totals
    )
    {
        if (totals == null || selected.Count == 0)
        {
            return selected;
        }

        var columns = selected
            .GroupBy(row => (row.PeriodStart, row.PeriodEnd, row.Unit))
            .ToDictionary(group => group.Key, group => group.ToList());
        var incomplete = columns
            .Where(column =>
            {
                var (start, end, unit) = column.Key;
                var sum = column.Value.Sum(row => row.Value);
                return column.Value.Count > 1
                    && !totals.ForSpan(start, end, unit).Any(total => sum == total.Value);
            })
            .Select(column => column.Key)
            .ToHashSet();
        if (incomplete.Count == 0)
        {
            return selected;
        }

        var filings = facts
            .Where(row =>
                !row.IsCrossCutRollup
                && row.PeriodStart.HasValue
                && row.DocumentIds is [var id]
                && id != Guid.Empty
            )
            .GroupBy(row => (Document: row.DocumentIds[0], row.FiledDate, row.Axis, row.Unit))
            .Where(filing =>
                filing.Any(row => incomplete.Contains((row.PeriodStart, row.PeriodEnd, row.Unit)))
            )
            .SelectMany(filing => ResolveFiling(filing, totals))
            .ToLookup(column => (column.Start, column.End, column.Unit));

        var changed = false;
        foreach (var span in incomplete)
        {
            var current = columns[span];
            var matches = filings[span].ToList();
            if (!matches.Exists(match => MatchesFilingEvidence(current, match)))
            {
                continue;
            }

            // An older filing can identify a carried overlap. Use the newest complete scheme
            // only when it also covers the latest facts already selected for this column.
            var latest = current.Max(row => row.FiledDate);
            var displayedTotals = totals.ForSpan(span.PeriodStart, span.PeriodEnd, span.Unit);
            var replacements = matches
                .Where(match =>
                    match.Filed >= latest
                    && displayedTotals.Any(total => total.Value == match.Rows.Sum(row => row.Value))
                    && current.All(row => row.Axis == match.Axis)
                    && current
                        .Where(row => row.FiledDate == match.Filed)
                        .All(row => row.DocumentIds is [var id] && id == match.Document)
                )
                .OrderByDescending(match => match.Filed)
                .Take(2)
                .ToList();
            if (
                replacements.Count == 0
                || (replacements.Count == 2 && replacements[0].Filed == replacements[1].Filed)
            )
            {
                continue;
            }
            columns[span] = replacements[0].Rows;
            changed = true;
        }

        return changed ? columns.Values.SelectMany(rows => rows).ToList() : selected;
    }

    private static bool MatchesFilingEvidence(
        List<DimensionalRevenueRow> current,
        FilingScheme scheme
    )
    {
        bool IsFromFiling(DimensionalRevenueRow row) =>
            row.Axis == scheme.Axis && row.DocumentIds is [var id] && id == scheme.Document;

        return current.Exists(row =>
                IsFromFiling(row) && scheme.Overlaps.Contains(XbrlMemberNames.Fold(row.Member))
            )
            // The arithmetic subtotal filter can have removed the total already. In that case
            // the same complete set of operating segments still needs its stated adjustments.
            || (
                scheme.AddedAdjustmentCount > 0
                && current.Count == scheme.Rows.Count - scheme.AddedAdjustmentCount
                && current.All(row =>
                    IsFromFiling(row) && scheme.Rows.Take(current.Count).Contains(row)
                )
            );
    }

    private static IEnumerable<FilingScheme> ResolveFiling(
        IEnumerable<DimensionalRevenueRow> filing,
        RevenueBreakdownTotals totals
    )
    {
        var periods = filing
            .GroupBy(row => (row.PeriodStart, row.PeriodEnd))
            .OrderBy(period => period.Key.PeriodEnd)
            .ThenBy(period => period.Key.PeriodStart)
            .Select(period =>
                period
                    .GroupBy(row => XbrlMemberNames.Fold(row.Member), StringComparer.Ordinal)
                    .ToDictionary(
                        member => member.Key,
                        member => OrderRows(member).ToArray(),
                        StringComparer.Ordinal
                    )
            )
            .ToList();
        var aliases = CoFiledAliases(periods);
        var columns = periods
            .Select(period =>
            {
                var first = period.Values.First()[0];
                var parents = totals.ForFiling(first).ToList();
                var parent = parents.FirstOrDefault();
                if (
                    parents.Any(other =>
                        other.ConceptRank == parent.ConceptRank
                        && (other.ConceptId != parent.ConceptId || other.Value != parent.Value)
                    ) || period.Values.Any(versions => !Unambiguous(versions))
                )
                {
                    parent = null;
                }
                return (Rows: period, First: first, Parent: parent);
            })
            .ToList();
        var trimmed = columns
            .Select(column => WithoutFilingOverlaps(column.Rows, column.Parent, aliases))
            .ToList();
        var needsSubtotalProof = trimmed
            .Where(
                (rows, i) =>
                    rows.Count < columns[i].Rows.Count
                    && ReconcileFiling(rows, columns[i].Parent, totals, aliases) == null
            )
            .Any();
        var subtotals = needsSubtotalProof ? FilingSubtotals(trimmed) : [];

        for (var index = 0; index < columns.Count; index++)
        {
            var (original, first, parent) = columns[index];
            var before = original.Values.Select(rows => rows[0]).ToList();
            var reconciled = ReconcileFiling(before, parent, totals);
            if (reconciled != null)
            {
                yield return Scheme(reconciled, []);
                continue;
            }

            // Stated adjustments can reconcile two legitimately equal segments.
            var withoutTotal = WithoutFilingTotal(before, parent);
            var addedAdjustmentCount = 0;
            if (!ReferenceEquals(withoutTotal, before))
            {
                reconciled = ReconcileFiling(withoutTotal, parent, totals);
                if (reconciled != null)
                {
                    addedAdjustmentCount = reconciled.Count - withoutTotal.Count;
                }
            }

            var candidates = trimmed[index];
            reconciled ??= ReconcileQualifiedBasis(original, aliases, parent, totals);
            if (reconciled == null && candidates.Count >= before.Count)
            {
                continue;
            }

            reconciled ??= ReconcileFiling(candidates, parent, totals, aliases);
            if (reconciled == null && subtotals.Count != 0)
            {
                candidates = candidates
                    .Where(row => !subtotals.Contains(MemberBasis(row)))
                    .ToList();
                reconciled = ReconcileFiling(candidates, parent, totals, aliases);
            }
            if (reconciled != null)
            {
                var kept = reconciled
                    .Select(row => XbrlMemberNames.Fold(row.Member))
                    .ToHashSet(StringComparer.Ordinal);
                yield return Scheme(
                    reconciled,
                    original
                        .Keys.Where(member => !kept.Contains(member))
                        .ToHashSet(StringComparer.Ordinal),
                    addedAdjustmentCount
                );
            }

            FilingScheme Scheme(
                List<DimensionalRevenueRow> rows,
                HashSet<string> overlaps,
                int addedAdjustmentCount = 0
            ) =>
                new(
                    first.PeriodStart,
                    first.PeriodEnd,
                    first.Unit,
                    first.Axis,
                    first.FiledDate,
                    first.DocumentIds[0],
                    rows,
                    overlaps,
                    addedAdjustmentCount
                );
        }
    }

    private static List<(string First, string Second)> CoFiledAliases(
        List<Dictionary<string, DimensionalRevenueRow[]>> periods
    )
    {
        var members = periods
            .SelectMany(period => period.Keys)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (members.Count > XbrlMemberRenames.MaxMembers)
        {
            return [];
        }

        var pairs = new List<(string First, string Second)>();
        var byMember = periods
            .SelectMany(period => period.Select(pair => (pair.Key, pair.Value, Period: period)))
            .ToLookup(item => item.Key, StringComparer.Ordinal);
        for (var first = 0; first < members.Count; first++)
        {
            for (var second = first + 1; second < members.Count; second++)
            {
                var left = members[first];
                var right = members[second];
                var shared = byMember[left]
                    .Where(item => item.Period.ContainsKey(right))
                    .Select(item => (Left: item.Value, Right: item.Period[right]))
                    .ToList();
                if (
                    shared.Count(pair => pair.Left[0].Value > 0m)
                        >= XbrlMemberRenames.MinimumOverlappingPeriods
                    && shared.All(pair =>
                        pair.Left[0].Value >= 0m
                        && pair.Left[0].Value == pair.Right[0].Value
                        && Unambiguous(pair.Left)
                        && Unambiguous(pair.Right)
                        && !pair.Left.Any(row =>
                            pair.Right.Any(other =>
                                row.ConceptRank == other.ConceptRank
                                && row.IsOperatingSegmentsQualified
                                    == other.IsOperatingSegmentsQualified
                                && row.Value != other.Value
                            )
                        )
                    )
                )
                {
                    pairs.Add((left, right));
                }
            }
        }

        var partners = pairs
            .SelectMany(pair => new[] { pair.First, pair.Second })
            .ToLookup(member => member, StringComparer.Ordinal);
        return pairs
            .Where(pair => partners[pair.First].Count() == 1 && partners[pair.Second].Count() == 1)
            .ToList();
    }

    private static bool Unambiguous(DimensionalRevenueRow[] rows) =>
        rows.All(row =>
            row.ConceptRank != rows[0].ConceptRank
            || row.IsOperatingSegmentsQualified != rows[0].IsOperatingSegmentsQualified
            || row.Value == rows[0].Value
        );

    private static List<DimensionalRevenueRow> WithoutFilingOverlaps(
        Dictionary<string, DimensionalRevenueRow[]> rows,
        ConsolidatedRevenueRow parent,
        List<(string First, string Second)> aliases
    )
    {
        if (parent == null)
        {
            return rows.Values.Select(versions => versions[0]).ToList();
        }

        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (first, second) in aliases)
        {
            if (
                rows.TryGetValue(first, out var left)
                && rows.TryGetValue(second, out var right)
                && left[0].IsOperatingSegmentsQualified == right[0].IsOperatingSegmentsQualified
            )
            {
                var keep = new[] { left, right }
                    .OrderBy(member => member[0].ConceptRank)
                    .ThenByDescending(member => member.Length)
                    .ThenByDescending(member => IsStandardMember(member[0].Member))
                    .ThenBy(member => member[0].Member, StringComparer.Ordinal)
                    .First();
                removed.Add(keep == left ? second : first);
            }
        }

        var remaining = rows.Where(pair => !removed.Contains(pair.Key))
            .Select(pair => pair.Value[0])
            .ToList();
        return WithoutFilingTotal(remaining, parent);
    }

    private static List<DimensionalRevenueRow> WithoutFilingTotal(
        List<DimensionalRevenueRow> rows,
        ConsolidatedRevenueRow parent
    )
    {
        if (parent == null || rows.Count < 3)
        {
            return rows;
        }

        var matches = rows.Where(row =>
                row.Value == parent.Value && row.ConceptRank == parent.ConceptRank
            )
            .Take(2)
            .ToList();
        return matches.Count == 1
            ? rows.Where(row => !ReferenceEquals(row, matches[0])).ToList()
            : rows;
    }

    private static List<DimensionalRevenueRow> ReconcileQualifiedBasis(
        Dictionary<string, DimensionalRevenueRow[]> rows,
        List<(string First, string Second)> aliases,
        ConsolidatedRevenueRow parent,
        RevenueBreakdownTotals totals
    )
    {
        if (
            parent == null
            || rows.Values.Any(versions =>
                versions[0].IsOperatingSegmentsQualified != true && versions[0].Value < 0m
            )
            || !aliases.Exists(pair =>
                rows.TryGetValue(pair.First, out var left)
                && rows.TryGetValue(pair.Second, out var right)
                && left[0].IsOperatingSegmentsQualified is bool leftBasis
                && right[0].IsOperatingSegmentsQualified == !leftBasis
                && left[0].ConceptRank == parent.ConceptRank
                && right[0].ConceptRank == parent.ConceptRank
            )
        )
        {
            return null;
        }

        // A genuine duplicate across reporting bases can identify two overlapping views.
        // Only an independently complete qualified view can displace the mixed rows.
        var qualified = rows
            .Values.Select(versions => versions[0])
            .Where(row => row.IsOperatingSegmentsQualified == true)
            .ToList();
        return qualified.Count < 2 ? null : ReconcileFiling(qualified, parent, totals);
    }

    private static bool IsStandardMember(string member)
    {
        var separator = member.IndexOf(':');
        return separator > 0 && StandardXbrlPrefixes.IsStandard(member[..separator]);
    }

    private static (string Member, bool? Qualified, int Rank) MemberBasis(
        DimensionalRevenueRow row
    ) => (XbrlMemberNames.Fold(row.Member), row.IsOperatingSegmentsQualified, row.ConceptRank);

    private static HashSet<(string Member, bool? Qualified, int Rank)> FilingSubtotals(
        List<List<DimensionalRevenueRow>> periods
    )
    {
        var rows = periods.Select(period => period.ToDictionary(MemberBasis)).ToList();
        return rows.SelectMany(period => period.Keys)
            .Distinct()
            .GroupBy(member => (member.Qualified, member.Rank))
            .SelectMany(basis =>
            {
                var series = basis
                    .Select(member => new AxisMemberSeries(
                        member.Member,
                        member.Member,
                        rows.Select(period => period.GetValueOrDefault(member)?.Value).ToList()
                    ))
                    .ToList();
                var kept = ArithmeticRollupMembers
                    .FilterFiling(series)
                    .Select(member => member.Member)
                    .ToHashSet(StringComparer.Ordinal);
                return basis.Where(member => !kept.Contains(member.Member));
            })
            .ToHashSet();
    }

    private static List<DimensionalRevenueRow> ReconcileFiling(
        List<DimensionalRevenueRow> members,
        ConsolidatedRevenueRow parent,
        RevenueBreakdownTotals totals,
        IReadOnlyList<(string First, string Second)> aliases = null
    )
    {
        if (
            parent == null
            || parent.Value <= 0m
            || members.Count == 0
            || members.Any(row => row.ConceptRank != parent.ConceptRank)
            || members.Any(row =>
                row.IsOperatingSegmentsQualified != members[0].IsOperatingSegmentsQualified
            )
        )
        {
            return null;
        }

        var sum = members.Sum(row => row.Value);
        if (sum == parent.Value)
        {
            return members;
        }

        if (
            members[0].IsOperatingSegmentsQualified == true
            && SegmentAxes.Contains(members[0].Axis)
        )
        {
            var adjustments = totals
                .SegmentReconciliationFor(members[0])
                .Where(row =>
                    row.Value != 0m
                    && !members.Exists(member =>
                        XbrlMemberNames.Comparer.Equals(member.Member, row.Member)
                    )
                )
                .ToList();
            var separate = adjustments.Where(row => sum + row.Value == parent.Value).ToList();
            var useAll =
                adjustments.Count > 1
                && adjustments.Select(row => row.Member).Distinct(XbrlMemberNames.Comparer).Count()
                    == adjustments.Count
                && sum + adjustments.Sum(row => row.Value) == parent.Value;
            if (useAll && separate.Count == 0)
            {
                return
                [
                    .. members,
                    .. adjustments.Select(row => row with { Axis = members[0].Axis }),
                ];
            }
            if (!useAll && separate.Count == 1)
            {
                return [.. members, separate[0] with { Axis = members[0].Axis }];
            }
        }

        if (aliases == null || sum <= parent.Value)
        {
            return null;
        }

        if (sum < parent.Value * 2m)
        {
            return ReconcileSharedSchemes(members, sum - parent.Value, aliases);
        }

        var scheme = CollapseOverlappingSchemes(members, [parent.Value], 0m);
        return ReferenceEquals(scheme, members) ? null : scheme;
    }

    private static List<DimensionalRevenueRow> ReconcileSharedSchemes(
        List<DimensionalRevenueRow> members,
        decimal excess,
        IReadOnlyList<(string First, string Second)> aliases
    )
    {
        if (
            members.Count > ArithmeticRollupMembers.MaxSearchMembers
            || members.Any(row => row.Value <= 0m)
        )
        {
            return null;
        }

        // Two complete schemes can share rows. Each must omit the same excess, and the
        // two omission sets must be disjoint so every reported line belongs to a scheme.
        var omissions = new List<(int Mask, decimal Deviation)>();
        var budget = MaxSubsetSearchNodes;
        EnumerateFullTotalSubsets(members, 0, 0, 0m, excess, 0m, omissions, ref budget);
        if (budget <= 0 || omissions.Count > MaxCoverSubsets)
        {
            return null;
        }
        var pairs = omissions
            .SelectMany(
                (first, index) =>
                    omissions
                        .Skip(index + 1)
                        .Where(second => (first.Mask & second.Mask) == 0)
                        .Select(second => (first.Mask, Other: second.Mask))
            )
            .Take(2)
            .ToList();
        if (pairs.Count != 1)
        {
            return null;
        }
        var (left, right) = pairs[0];
        // Exchanging one line for another needs the same proof as any other member alias.
        if (BitOperations.IsPow2(left) && BitOperations.IsPow2(right))
        {
            var first = XbrlMemberNames.Fold(members[BitOperations.TrailingZeroCount(left)].Member);
            var second = XbrlMemberNames.Fold(
                members[BitOperations.TrailingZeroCount(right)].Member
            );
            if (!aliases.Contains((first, second)) && !aliases.Contains((second, first)))
            {
                return null;
            }
        }

        List<DimensionalRevenueRow> Keep(int omit) =>
            members.Where((_, index) => (omit & (1 << index)) == 0).ToList();
        return new[] { Keep(left), Keep(right) }
            .OrderByDescending(scheme => scheme.Count)
            .ThenBy(
                scheme =>
                    string.Join(
                        "|",
                        scheme.Select(row => row.Member).Order(StringComparer.Ordinal)
                    ),
                StringComparer.Ordinal
            )
            .First();
    }

    private sealed record FilingScheme(
        DateOnly? Start,
        DateOnly End,
        string Unit,
        string Axis,
        DateOnly Filed,
        Guid Document,
        List<DimensionalRevenueRow> Rows,
        HashSet<string> Overlaps,
        int AddedAdjustmentCount
    );
}
