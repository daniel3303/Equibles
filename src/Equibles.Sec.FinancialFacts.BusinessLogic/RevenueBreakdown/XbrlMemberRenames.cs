namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

/// <summary>
/// Unifies one line an issuer tagged under two extension QNames across its own filings,
/// beyond what the case/underscore fold can see. Palantir tagged pltr:CommercialMember in
/// every 10-K but pltr:CommercialSegmentMember in the FY2024 one; ReconcileToTotal keeps
/// each period's LATEST filing, so FY2022 survived only under the FY2024 spelling and the
/// pivot split one segment into a "Commercial" row with a hole and a one-cell
/// "Commercial Segment" row (EquiblesCommercial, PLTR review 2026-09-19).
///
/// No name is compared. Two members are the same line only by arithmetic, the bar
/// KpiSegmentRenameContinuity sets for the KPI splice: they never appear together in one
/// filing (two members tagged side by side are two members), they overlap on at least
/// <see cref="MinimumOverlappingPeriods"/> exact (start, end, unit) periods, every overlap
/// states the same positive figure to the cent (a restated comparative repeats the number;
/// a re-segmentation does not), and no overlap contradicts. A period one filing states
/// twice with two figures is no evidence either way, so the verdict never depends on the
/// order rows arrive in. One unequal overlap disproves
/// the pair outright and dissolves any group it would have joined through a bridging
/// member. Proven pairs union transitively; the representative is the latest-filed
/// spelling, the same choice BuildAxisSeries makes for a fold group, so a rewritten
/// row's Member is what the axis would have shown anyway.
/// </summary>
public static class XbrlMemberRenames
{
    // Two exactly-equal positive overlaps prove a rename; one could be a round-value
    // coincidence. The same bar ArithmeticRollupMembers and the KPI splice use.
    public const int MinimumOverlappingPeriods = 2;

    // Combinatorial guard: pairs are enumerated exhaustively, so an axis wider than this
    // is returned exactly as tagged. Breakdown axes carry well under this in practice.
    public const int MaxMembers = 64;

    /// <summary>Rewrites every proven spelling of a line to its latest-filed one; other rows stay as tagged.</summary>
    /// <param name="compareByBasis">
    /// Compare an external amount only with an external one and an operating-segment amount only with
    /// an operating-segment one, so a filing that states both still proves or contradicts a pair.
    /// </param>
    public static List<DimensionalRevenueRow> Unify(
        IReadOnlyList<DimensionalRevenueRow> rows,
        bool compareByBasis = false
    )
    {
        if (rows == null)
        {
            return [];
        }
        var members = rows.GroupBy(r => XbrlMemberNames.Fold(r.Member), StringComparer.Ordinal)
            .Select(g => new MemberEvidence(
                g.Key,
                g.Select(r => r.FiledDate).ToHashSet(),
                g.GroupBy(r => (r.PeriodStart, r.PeriodEnd, r.Unit))
                    .ToDictionary(p => p.Key, p => LatestStatedValues(p, compareByBasis)),
                g.OrderByDescending(r => r.FiledDate)
                    .ThenByDescending(r => r.PeriodEnd)
                    .ThenBy(r => r.Member, StringComparer.Ordinal)
                    .First()
            ))
            .ToList();
        if (members.Count < 2 || members.Count > MaxMembers)
        {
            return rows.ToList();
        }

        var parent = Enumerable.Range(0, members.Count).ToArray();
        var disproven = new List<(int, int)>();
        for (var i = 0; i < members.Count; i++)
        {
            for (var j = i + 1; j < members.Count; j++)
            {
                switch (Judge(members[i], members[j]))
                {
                    case Verdict.Proven:
                        Union(parent, i, j);
                        break;
                    case Verdict.Contradicted:
                    case Verdict.CoFiled:
                        disproven.Add((i, j));
                        break;
                }
            }
        }

        // A disproven pair that still landed in one group (through a bridging member)
        // dissolves the whole group: two spellings tagged side by side, or stating
        // different figures, cannot be one line however a third spelling matches both.
        var dissolved = disproven
            .Where(pair => Find(parent, pair.Item1) == Find(parent, pair.Item2))
            .Select(pair => Find(parent, pair.Item1))
            .ToHashSet();

        // Only a group that actually joined two spellings rewrites anything; a lone
        // spelling keeps its rows byte-identical.
        var representative = new Dictionary<int, string>();
        foreach (var group in Enumerable.Range(0, members.Count).GroupBy(i => Find(parent, i)))
        {
            if (dissolved.Contains(group.Key) || group.Count() < 2)
            {
                continue;
            }
            representative[group.Key] = group
                .Select(i => members[i].Latest)
                .OrderByDescending(r => r.FiledDate)
                .ThenByDescending(r => r.PeriodEnd)
                .ThenBy(r => r.Member, StringComparer.Ordinal)
                .First()
                .Member;
        }
        if (representative.Count == 0)
        {
            return rows.ToList();
        }

        var indexByFold = members
            .Select((m, index) => (m.Fold, index))
            .ToDictionary(t => t.Fold, t => t.index, StringComparer.Ordinal);
        return rows.Select(r =>
            {
                var group = Find(parent, indexByFold[XbrlMemberNames.Fold(r.Member)]);
                return
                    representative.TryGetValue(group, out var member)
                    && !string.Equals(member, r.Member, StringComparison.Ordinal)
                    ? r with
                    {
                        Member = member,
                    }
                    : r;
            })
            .ToList();
    }

    /// <summary>
    /// Rewrites members to the names another measure's rows were joined under. A segment renamed in revenue
    /// is renamed in operating income too, unless these rows contradict it: one filing states a
    /// period under both names, or the two names' amounts for a period differ on the same basis.
    /// </summary>
    /// <param name="rows">The rows of this measure, after its own joins.</param>
    /// <param name="joinedNames">Folded member name to the name the other measure shows it under.</param>
    public static List<DimensionalRevenueRow> Carry(
        IReadOnlyList<DimensionalRevenueRow> rows,
        IReadOnlyDictionary<string, string> joinedNames
    )
    {
        if (joinedNames == null || joinedNames.Count == 0)
        {
            return rows.ToList();
        }

        var contradicted = new HashSet<string>(StringComparer.Ordinal);
        var lines = rows.GroupBy(row => XbrlMemberNames.Fold(row.Member), StringComparer.Ordinal)
            .GroupBy(
                member =>
                    XbrlMemberNames.Fold(joinedNames.GetValueOrDefault(member.Key, member.Key)),
                StringComparer.Ordinal
            )
            .Select(line =>
                line.Select(member =>
                        (
                            Name: member.Key,
                            Periods: member.ToLookup(r => (r.PeriodStart, r.PeriodEnd, r.Unit))
                        )
                    )
                    .ToList()
            );
        foreach (var members in lines)
        {
            for (var i = 0; i < members.Count; i++)
            {
                for (var j = i + 1; j < members.Count; j++)
                {
                    var (a, b) = (members[i], members[j]);
                    if (a.Periods.Any(period => Contradict(period, b.Periods[period.Key])))
                    {
                        contradicted.Add(a.Name);
                        contradicted.Add(b.Name);
                    }
                }
            }
        }

        return rows.Select(row =>
            {
                var member = XbrlMemberNames.Fold(row.Member);
                return
                    !contradicted.Contains(member) && joinedNames.TryGetValue(member, out var name)
                    ? row with
                    {
                        Member = name,
                    }
                    : row;
            })
            .ToList();
    }

    private static bool Contradict(
        IEnumerable<DimensionalRevenueRow> period,
        IEnumerable<DimensionalRevenueRow> other
    )
    {
        var others = other.ToList();
        if (others.Count == 0)
        {
            return false;
        }
        var filings = others.Select(row => row.FiledDate).ToHashSet();
        return period.Any(row => filings.Contains(row.FiledDate))
            || SameBasis(LatestStatedValues(period, true), LatestStatedValues(others, true))
                .Exists(pair => pair.Value != pair.Other);
    }

    private enum Verdict
    {
        Unproven,
        Proven,
        Contradicted,
        CoFiled,
    }

    private static Verdict Judge(MemberEvidence a, MemberEvidence b)
    {
        // Tagged side by side in one filing: two members, whatever their values say.
        if (a.FiledDates.Overlaps(b.FiledDates))
        {
            return Verdict.CoFiled;
        }
        var sameBasisMatches = 0;
        var crossBasisMatches = 0;
        var crossBasisDiffers = false;
        foreach (var (period, stated) in a.LatestByPeriod)
        {
            if (!b.LatestByPeriod.TryGetValue(period, out var others))
            {
                continue;
            }
            var sameBasis = SameBasis(stated, others);
            if (sameBasis.Exists(pair => pair.Value != pair.Other))
            {
                return Verdict.Contradicted;
            }
            // A filer can move a line to the other basis while renaming it. With no basis in common, a repeated
            // amount still speaks for the pair. A different one may only be sales between segments, so it
            // never contradicts the pair, but a proof that needs such repeated amounts cannot stand beside it.
            // Two equal bases of one period are still one overlap.
            if (sameBasis.Count > 0)
            {
                if (sameBasis.Exists(pair => pair.Value > 0m))
                {
                    sameBasisMatches++;
                }
            }
            else if (stated.Exists(x => x.Value > 0m && others.Exists(y => y.Value == x.Value)))
            {
                crossBasisMatches++;
            }
            else if (
                stated.Count > 0
                && others.Count > 0
                && !stated.Exists(x => others.Exists(y => y.Value == x.Value))
            )
            {
                crossBasisDiffers = true;
            }
        }
        var proven =
            sameBasisMatches >= MinimumOverlappingPeriods
            || (
                !crossBasisDiffers
                && sameBasisMatches + crossBasisMatches >= MinimumOverlappingPeriods
            );
        return proven ? Verdict.Proven : Verdict.Unproven;
    }

    // Not a Join: it skips null keys, and an unknown basis compares with an unknown one.
    private static List<(decimal Value, decimal Other)> SameBasis(
        List<(bool? Basis, decimal Value)> stated,
        List<(bool? Basis, decimal Value)> others
    ) =>
        stated
            .SelectMany(x =>
                others.Where(y => y.Basis == x.Basis).Select(y => (x.Value, Other: y.Value))
            )
            .ToList();

    private static int Find(int[] parent, int i)
    {
        while (parent[i] != i)
        {
            parent[i] = parent[parent[i]];
            i = parent[i];
        }
        return i;
    }

    private static void Union(int[] parent, int a, int b)
    {
        var rootA = Find(parent, a);
        var rootB = Find(parent, b);
        if (rootA != rootB)
        {
            parent[Math.Max(rootA, rootB)] = Math.Min(rootA, rootB);
        }
    }

    // The figures a member's latest filing states for one period, one per basis when bases are compared.
    // A basis the filing states twice with different figures is left out: it is no evidence either way,
    // which also keeps the verdict independent of row order.
    private static List<(bool? Basis, decimal Value)> LatestStatedValues(
        IEnumerable<DimensionalRevenueRow> period,
        bool compareByBasis
    )
    {
        var latest = period.Max(r => r.FiledDate);
        return period
            .Where(r => r.FiledDate == latest)
            .GroupBy(r => compareByBasis ? r.IsOperatingSegmentsQualified : null)
            .Select(basis => (basis.Key, Values: basis.Select(r => r.Value).Distinct().ToList()))
            .Where(basis => basis.Values.Count == 1)
            .Select(basis => (basis.Key, basis.Values[0]))
            .ToList();
    }

    private sealed record MemberEvidence(
        string Fold,
        HashSet<DateOnly> FiledDates,
        Dictionary<
            (DateOnly? PeriodStart, DateOnly PeriodEnd, string Unit),
            List<(bool? Basis, decimal Value)>
        > LatestByPeriod,
        DimensionalRevenueRow Latest
    );
}
