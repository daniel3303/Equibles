using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

/// <summary>
/// The ONE selection lane for revenue disaggregated by business segment, geography and
/// product/service from dimensional XBRL facts. Every surface serving a revenue
/// breakdown — the MCP tool, the commercial REST endpoint and the portal — must build
/// its member sets and values through this class, so the transports can never disagree
/// on what a company's segments are (EquiblesCommercial#7166). Consumers keep their own
/// queries and rendering; the selection rules live here.
/// </summary>
public static partial class RevenueBreakdownCore
{
    // Issuers moved geography/product from us-gaap to the srt taxonomy in 2018; both
    // QNames identify the same axis, so each bucket accepts both spellings. IFRS filers
    // (20-F, 40-F) tag the same three cuts on the ifrs-full IFRS 8 axes. The us-gaap
    // segment axis stays first: writers that need one segment axis take index 0.
    public static readonly string[] SegmentAxes =
    [
        "us-gaap:StatementBusinessSegmentsAxis",
        "ifrs-full:SegmentsAxis",
    ];
    public static readonly string[] GeographyAxes =
    [
        "srt:StatementGeographicalAxis",
        "us-gaap:StatementGeographicalAxis",
        "ifrs-full:GeographicalAreasAxis",
    ];
    public static readonly string[] ProductAxes =
    [
        "srt:ProductOrServiceAxis",
        "us-gaap:ProductOrServiceAxis",
        "ifrs-full:ProductsAndServicesAxis",
    ];
    public static readonly string[] AllAxes = [.. SegmentAxes, .. GeographyAxes, .. ProductAxes];

    // The canonical family order — used only to break ties deterministically when two
    // partner families score identically in the cross-cut roll-up.
    public static readonly string[][] AxisFamilies = [SegmentAxes, GeographyAxes, ProductAxes];

    // srt:ConsolidationItemsAxis = us-gaap:OperatingSegmentsMember is a transparent
    // qualifier ("this figure is a pure operating-segment total"), not a second slice of
    // the value. A fact carrying it alongside one real axis still partitions total revenue,
    // so it must not be discarded as a cross-cut. Issuers such as Apple tag every operating
    // segment this way from FY2025 on, which otherwise drops the latest fiscal year (#3628).
    public const string ConsolidationItemsAxis = "srt:ConsolidationItemsAxis";
    public const string OperatingSegmentsMember = "us-gaap:OperatingSegmentsMember";

    // The IFRS 8 counterpart: ifrs-full:SegmentConsolidationItemsAxis =
    // ifrs-full:OperatingSegmentsMember. Its other members (intersegment eliminations,
    // material reconciling items, unallocated amounts) are reconciling lines, never a
    // segment, so a fact carrying one is excluded exactly like a US corporate or
    // elimination member. Queries test both arrays (EF translates array Contains).
    public static readonly string[] QualifierAxes =
    [
        ConsolidationItemsAxis,
        "ifrs-full:SegmentConsolidationItemsAxis",
    ];
    public static readonly string[] QualifierMembers =
    [
        OperatingSegmentsMember,
        "ifrs-full:OperatingSegmentsMember",
    ];

    // How close a member set must sum to consolidated total revenue to count as a
    // complete re-disaggregation (see ReconcileToTotal). Half a percent absorbs
    // rounding and minor unit scaling without admitting a partial amendment.
    public const decimal ReconciliationTolerance = 0.005m;

    // Combinatorial guards for the overlapping-scheme collapse (see FindFullTotalPartition).
    // Three independent bounds, each with its own job:
    //  - MaxCollapseMembers = 31 keeps every index inside the 32 bits the subset bitmasks
    //    address — past 32 members `1 << i` aliases (the shift count wraps) and the cover
    //    search degenerated into a non-terminating loop. 31 deliberately does NOT try to
    //    bound cost: a 13-20-member axis is cheap to search and collapsing it is
    //    load-bearing (#3897 double-count), so a tighter cap would silently re-open that
    //    bug there.
    //  - MaxSubsetSearchNodes is the cost bound. Node count ≤ 2^members, so from ~18
    //    near-equal members the enumeration can pass 200k nodes; the budget stops it in
    //    bounded time regardless of shape, and an exhausted budget discards the
    //    (incomplete) result.
    //  - MaxCoverSubsets bounds the cover search's input. ≤ 2^12 keeps FindBestCover no
    //    worse than it ever was under the search's original "well under 15 members"
    //    assumption; a genuine overlap yields a handful of full-total subsets.
    private const int MaxCollapseMembers = 31;
    private const int MaxSubsetSearchNodes = 200_000;
    private const int MaxCoverSubsets = 4_096;

    /// <summary>
    /// Rolls TWO-dimensional cross-cut facts up onto one axis family, ONLY for periods
    /// where the family has no single-axis cut (a reported single-axis disaggregation
    /// always beats a derived roll-up). Filers can move a cut to two-dimensional tagging
    /// entirely (SoFi tags every product fact product × segment from FY2023; XOM tags
    /// segments and geographies only in cross-cuts after its 2022 reorganisation), which
    /// the single-axis query rightly excludes — without the roll-up those axes freeze at
    /// the last single-axis fiscal year.
    ///
    /// The roll-up NEVER mixes partner families: a member's legs are summed over exactly
    /// one partner axis family per period. Summing legs from several partner families
    /// counts the same revenue once per family — XOM's geography axis published ~2.34×
    /// consolidated revenue that way (product×geo legs plus geo×segment legs both
    /// credited to each country; EquiblesCommercial#7166). One partner family is chosen
    /// per (period, unit): the family whose member sum reconciles best against the
    /// consolidated totals — reconciling within tolerance wins outright, otherwise the
    /// smallest relative deviation; ties break on more members (the more granular view),
    /// then canonical family order. Per (member, partner-member) the latest-filed leg
    /// wins before the sum — the standard restatement rule — and the rolled row carries
    /// the newest leg's filing date with the smallest leg fiscal year as its identity.
    /// </summary>
    public static List<DimensionalRevenueRow> RollUpCrossCuts(
        IReadOnlyList<CrossCutRevenueRow> crossCuts,
        string[] family,
        IReadOnlyList<DimensionalRevenueRow> singleAxisRows,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals
    ) => RollUpCrossCuts(crossCuts, family, singleAxisRows, totals, null);

    /// <summary>Uses the exact-span consolidated facts when supplied.</summary>
    public static List<DimensionalRevenueRow> RollUpCrossCuts(
        IReadOnlyList<CrossCutRevenueRow> crossCuts,
        string[] family,
        IReadOnlyList<DimensionalRevenueRow> singleAxisRows,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals,
        RevenueBreakdownTotals exactTotals
    )
    {
        var coveredPeriods = singleAxisRows
            .Where(r => family.Contains(r.Axis))
            .Select(r => r.PeriodEnd)
            .ToHashSet();

        // Orient each cross-cut: exactly one side on the requested family, the other on a
        // DIFFERENT family (a cross-cut inside one family would double-count it).
        var oriented = crossCuts
            .Select(c =>
                family.Contains(c.AxisA) && !family.Contains(c.AxisB)
                    ? new
                    {
                        OwnAxis = c.AxisA,
                        OwnMember = c.MemberA,
                        OtherAxis = c.AxisB,
                        OtherMember = c.MemberB,
                        Row = c,
                    }
                : family.Contains(c.AxisB) && !family.Contains(c.AxisA)
                    ? new
                    {
                        OwnAxis = c.AxisB,
                        OwnMember = c.MemberB,
                        OtherAxis = c.AxisA,
                        OtherMember = c.MemberA,
                        Row = c,
                    }
                : null
            )
            .Where(c => c != null && !coveredPeriods.Contains(c.Row.PeriodEnd))
            .Select(c => new
            {
                c.OwnAxis,
                c.OwnMember,
                c.OtherAxis,
                c.OtherMember,
                c.Row,
                PartnerFamily = PartnerFamilyIndex(c.OtherAxis),
            })
            .Where(c => c.PartnerFamily >= 0)
            .ToList();

        var result = new List<DimensionalRevenueRow>();
        foreach (
            var periodGroup in oriented
                .GroupBy(c => (c.Row.PeriodStart, c.Row.PeriodEnd, c.Row.Unit))
                .OrderBy(group => group.Key.PeriodEnd)
                .ThenBy(group => group.Key.PeriodStart)
                .ThenBy(group => group.Key.Unit, StringComparer.Ordinal)
        )
        {
            // One rolled candidate per partner family present in this period.
            var candidates = periodGroup
                .GroupBy(c => c.PartnerFamily)
                .Select(fg => new
                {
                    Family = fg.Key,
                    Rows = fg.GroupBy(c => (c.OwnAxis, c.OwnMember))
                        .OrderBy(group => group.Key.OwnAxis, StringComparer.Ordinal)
                        .ThenBy(group => group.Key.OwnMember, StringComparer.Ordinal)
                        .Select(mg =>
                        {
                            var legs = mg.GroupBy(c => (c.OtherAxis, c.OtherMember))
                                .Select(leg =>
                                    leg.OrderByDescending(c => c.Row.FiledDate)
                                        .ThenBy(c => c.Row.ConceptRank)
                                        .ThenBy(c => c.Row.IsOperatingSegmentsQualified)
                                        .ThenBy(c => c.Row.AxisA, StringComparer.Ordinal)
                                        .ThenBy(c => c.Row.MemberA, StringComparer.Ordinal)
                                        .ThenBy(c => c.Row.AxisB, StringComparer.Ordinal)
                                        .ThenBy(c => c.Row.MemberB, StringComparer.Ordinal)
                                        .ThenByDescending(c => c.Row.FiscalYear)
                                        .ThenBy(c => c.Row.Value)
                                        .ThenBy(c => c.Row.DocumentId)
                                        .First()
                                        .Row
                                )
                                .ToList();
                            var bases = legs.Select(leg => leg.IsOperatingSegmentsQualified)
                                .Distinct()
                                .ToList();
                            return new DimensionalRevenueRow(
                                mg.Key.OwnAxis,
                                mg.Key.OwnMember,
                                periodGroup.Key.PeriodEnd,
                                legs.Sum(l => l.Value),
                                periodGroup.Key.Unit,
                                legs.Max(l => l.FiledDate),
                                periodGroup.Key.PeriodStart,
                                legs.Min(l => l.FiscalYear)
                            )
                            {
                                IsCrossCutRollup = true,
                                IsOperatingSegmentsQualified = bases.Count == 1 ? bases[0] : null,
                                DocumentIds = SourceIds(
                                    legs.Select(l => l.DocumentId.GetValueOrDefault())
                                ),
                            };
                        })
                        .ToList(),
                })
                .ToList();

            var totalCandidates =
                exactTotals == null
                    ? totals?.GetValueOrDefault((periodGroup.Key.PeriodEnd, periodGroup.Key.Unit))
                        ?? []
                    : exactTotals
                        .ForSpan(
                            periodGroup.Key.PeriodStart,
                            periodGroup.Key.PeriodEnd,
                            periodGroup.Key.Unit
                        )
                        .Select(row => row.Value)
                        .ToArray();
            var best = candidates
                .OrderBy(c => ReconciliationScore(c.Rows.Sum(r => r.Value), totalCandidates))
                .ThenByDescending(c => c.Rows.Count)
                .ThenBy(c => c.Family)
                .First();
            result.AddRange(best.Rows);
        }
        return result;
    }

    private static Guid[] SourceIds(IEnumerable<Guid> candidates)
    {
        var ids = candidates.Where(id => id != Guid.Empty).Distinct().Order().ToArray();
        return ids.Length == 0 ? null : ids;
    }

    // The index of the family an axis belongs to, -1 for an unknown axis. Drives the
    // per-partner grouping and the deterministic tie-break in RollUpCrossCuts.
    private static int PartnerFamilyIndex(string axis)
    {
        for (var i = 0; i < AxisFamilies.Length; i++)
        {
            if (AxisFamilies[i].Contains(axis))
            {
                return i;
            }
        }
        return -1;
    }

    // Relative deviation of a candidate member sum from its NEAREST consolidated total —
    // the roll-up's selection metric. No totals to compare against scores worst, so a
    // validated candidate always beats an unvalidatable one.
    private static decimal ReconciliationScore(decimal sum, IReadOnlyList<decimal> totals)
    {
        var best = decimal.MaxValue;
        foreach (var total in totals)
        {
            if (total == 0m)
            {
                continue;
            }
            var deviation = Math.Abs(sum - total) / Math.Abs(total);
            if (deviation < best)
            {
                best = deviation;
            }
        }
        return best;
    }

    /// <summary>
    /// Resolve the surviving (member, period) facts for one axis, one row per cell — all
    /// in a single pinned unit. The default rule keeps the latest-filed fact per
    /// (member, period) — correct for a restatement that re-reports a member with a new
    /// value. It is wrong when a later filing instead *drops* a member it has
    /// reclassified away (NVDA's Singapore, AMD's Japan/Europe, KO/CAT renames): nothing
    /// supersedes the dropped member, so it lingers from the older filing and the axis
    /// double-counts it.
    ///
    /// The fix is arithmetic, not pattern-matching: for each period, if the latest
    /// filing's own members already reconcile to a consolidated total revenue (in the
    /// same unit), that filing is a complete re-disaggregation — use only its members
    /// and discard anything carried over from older filings. Otherwise the latest filing
    /// only restated some members (a partial amendment), so fall back to the
    /// latest-filed-per-member merge that carries un-amended members forward.
    /// </summary>
    public static List<DimensionalRevenueRow> ReconcileToTotal(
        IEnumerable<DimensionalRevenueRow> axisRowsInUnit,
        string unit,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals
    ) => ReconcileToTotal(axisRowsInUnit, unit, totals, null);

    /// <summary>Uses the exact-span consolidated facts when supplied.</summary>
    public static List<DimensionalRevenueRow> ReconcileToTotal(
        IEnumerable<DimensionalRevenueRow> axisRowsInUnit,
        string unit,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals,
        RevenueBreakdownTotals exactTotals,
        bool selectBasis = true
    ) => SelectColumns(axisRowsInUnit, unit, totals, exactTotals, selectBasis);

    // When the members of one period partition into 2+ DISJOINT subsets that EACH
    // reconcile to a consolidated total revenue (with no member left over), the issuer
    // tagged multiple overlapping schemes on the same axis. Keep only the MOST GRANULAR
    // full-total subset (the most members — the most informative view); every full-total
    // subset is individually correct, so this only chooses which correct view to show,
    // never alters a number.
    //
    // Pure arithmetic, no member-name matching. The guard is strict: act only when the
    // members FULLY partition into >=2 disjoint full-total subsets. A single scheme, or a
    // partial overlap with no clean second full-total subset, is left unchanged — nothing
    // is dropped.
    private static List<DimensionalRevenueRow> CollapseOverlappingSchemes(
        List<DimensionalRevenueRow> periodRows,
        IReadOnlyList<decimal> candidates,
        decimal relativeTolerance = ReconciliationTolerance
    )
    {
        if (periodRows.Count < 2)
        {
            return periodRows;
        }

        foreach (var total in candidates.Where(t => t != 0m).Distinct())
        {
            var tolerance = Math.Abs(total) * relativeTolerance;

            // Skip the trivial case where the whole member set already equals the total —
            // that is one scheme, not an overlap of two.
            if (Math.Abs(periodRows.Sum(r => r.Value) - total) <= tolerance)
            {
                continue;
            }

            var partition = FindFullTotalPartition(periodRows, total, tolerance);
            if (partition != null && partition.Count >= 2)
            {
                // Keep the most granular subset; ties broken by the larger summed value,
                // then a stable member ordering, so the choice is deterministic.
                return partition
                    .OrderByDescending(subset => subset.Count)
                    .ThenByDescending(subset => subset.Sum(r => r.Value))
                    .ThenBy(
                        subset =>
                            string.Join(
                                "|",
                                subset.Select(r => r.Member).Order(StringComparer.Ordinal)
                            ),
                        StringComparer.Ordinal
                    )
                    .First();
            }
        }

        return periodRows;
    }

    // Partition the members into disjoint subsets that each sum to `total` (within
    // tolerance), covering every member exactly once. Returns the cover that minimises
    // the total deviation from `total` across its subsets — so the genuine schemes (each
    // summing to the exact consolidated figure) win over a tolerance-admitted near-miss
    // that stitches members from different schemes together. Returns null when no full
    // cover exists (not a clean overlap) or when any combinatorial bound trips — the
    // period then passes through exactly as reported, the search's existing fail-safe.
    private static List<List<DimensionalRevenueRow>> FindFullTotalPartition(
        List<DimensionalRevenueRow> periodRows,
        decimal total,
        decimal tolerance
    )
    {
        // Bitmask-width guard: 31 keeps every index inside the 32 bits the masks address.
        if (periodRows.Count > MaxCollapseMembers)
        {
            return null;
        }

        // Order once so every subset and the final cover are produced deterministically.
        var members = periodRows
            .OrderByDescending(r => r.Value)
            .ThenBy(r => r.Member, StringComparer.Ordinal)
            .ToList();

        // All subsets summing to total within tolerance, each as a bitmask over
        // `members`. The subset-count cap keeps the cover search's input no larger than
        // it ever was under the original assumption; a genuine overlap yields a handful
        // of full-total subsets.
        var fullTotalSubsets = new List<(int Mask, decimal Deviation)>();
        var budget = MaxSubsetSearchNodes;
        EnumerateFullTotalSubsets(
            members,
            0,
            0,
            0m,
            total,
            tolerance,
            fullTotalSubsets,
            ref budget
        );
        if (fullTotalSubsets.Count == 0 || budget <= 0 || fullTotalSubsets.Count > MaxCoverSubsets)
        {
            return null;
        }

        var (bestMasks, found) = FindBestCover(members.Count, fullTotalSubsets);
        if (!found)
        {
            return null;
        }

        return bestMasks
            .Select(mask =>
                Enumerable
                    .Range(0, members.Count)
                    .Where(i => (mask & (1 << i)) != 0)
                    .Select(i => members[i])
                    .ToList()
            )
            .ToList();
    }

    // Depth-first enumeration of every subset of members[startIndex..] whose running sum
    // reaches `total` within tolerance, recorded as a bitmask plus its absolute deviation
    // from total.
    //
    // `budget` counts down the visited nodes across the whole recursion: a set of
    // near-equal members can explore a large share of 2^n even under the member cap, so
    // the budget stops the walk in bounded time regardless of shape. An exhausted budget
    // means the enumeration is incomplete, so the caller must discard the result rather
    // than act on a partial list.
    private static void EnumerateFullTotalSubsets(
        List<DimensionalRevenueRow> members,
        int startIndex,
        int mask,
        decimal sum,
        decimal total,
        decimal tolerance,
        List<(int Mask, decimal Deviation)> output,
        ref int budget
    )
    {
        if (budget <= 0)
        {
            return;
        }
        budget--;

        if (mask != 0 && Math.Abs(sum - total) <= tolerance)
        {
            output.Add((mask, Math.Abs(sum - total)));
            // A superset only adds positive values, moving further from total — so stop
            // here. Negative members (segment operating losses) can under-enumerate past
            // this prune, which only ever SKIPS a collapse — any partition returned still
            // passes the full-total checks, so a wrong collapse remains impossible.
            return;
        }
        if (sum - total > tolerance)
        {
            return;
        }

        for (var i = startIndex; i < members.Count; i++)
        {
            EnumerateFullTotalSubsets(
                members,
                i + 1,
                mask | (1 << i),
                sum + members[i].Value,
                total,
                tolerance,
                output,
                ref budget
            );
            if (budget <= 0)
            {
                return;
            }
        }
    }

    // Choose the disjoint cover of all members (each index used once) built from the
    // full-total subsets, minimising summed deviation, then preferring more subsets.
    // Anchors each step on the lowest uncovered index so the search is forced and
    // bounded.
    private static (List<int> Masks, bool Found) FindBestCover(
        int memberCount,
        List<(int Mask, decimal Deviation)> subsets
    )
    {
        var allCovered = (1 << memberCount) - 1;
        List<int> best = null;
        var bestDeviation = decimal.MaxValue;

        void Search(int covered, List<int> chosen, decimal deviation)
        {
            if (deviation >= bestDeviation)
            {
                return;
            }
            if (covered == allCovered)
            {
                if (
                    best == null
                    || deviation < bestDeviation
                    || (deviation == bestDeviation && chosen.Count > best.Count)
                )
                {
                    best = [.. chosen];
                    bestDeviation = deviation;
                }
                return;
            }

            var anchor = 0;
            while ((covered & (1 << anchor)) != 0)
            {
                anchor++;
            }

            foreach (var (mask, dev) in subsets)
            {
                if ((mask & (1 << anchor)) != 0 && (mask & covered) == 0)
                {
                    chosen.Add(mask);
                    Search(covered | mask, chosen, deviation + dev);
                    chosen.RemoveAt(chosen.Count - 1);
                }
            }
        }

        Search(0, [], 0m);
        return (best ?? [], best != null);
    }

    /// <summary>
    /// Pivot one axis's rows into period-end columns (oldest first) × member rows, all in
    /// a single pinned unit (the latest-filed fact's, so a reporting-currency change
    /// can't mix currencies in one series). Filings re-report comparative prior years, so
    /// the latest-filed fact wins per (member, period-end); ReconcileToTotal runs on the
    /// single-unit rows first. Members merge under the XbrlMemberNames fold — an issuer
    /// respelling its own extension QName across filings (amd:DatacenterMember /
    /// amd:DataCenterMember) otherwise splits one member into two half-series — with the
    /// latest-filed spelling fronting the merged series. Arithmetic rollup members
    /// (subtotals an issuer tags ALONGSIDE their components — INTC's combined
    /// "CCG + DCAI + NEX", AAPL's parent Product line) are dropped last: they escape
    /// CollapseOverlappingSchemes because the subtotal plus the leftover members never
    /// partition into two full-total subsets, and the proof needs the same member's
    /// values across periods, so it runs on the pivoted members.
    /// </summary>
    public static AxisSeries BuildAxisSeries(
        List<DimensionalRevenueRow> rows,
        string[] axes,
        int maxYears,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals
    ) => BuildAxisSeries(rows, axes, maxYears, totals, null);

    /// <summary>Uses the exact-span consolidated facts when supplied.</summary>
    /// <param name="namesFrom">
    /// The revenue axis shown beside this one. Its joined names are taken over, so a renamed segment
    /// keeps one row in both, except where this measure's own facts contradict the join.
    /// </param>
    public static AxisSeries BuildAxisSeries(
        List<DimensionalRevenueRow> rows,
        string[] axes,
        int maxYears,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals,
        RevenueBreakdownTotals exactTotals,
        bool selectBasis = true,
        AxisSeries namesFrom = null
    )
    {
        var (unit, current, joinedNames) = SelectAxis(
            rows,
            axes,
            totals,
            exactTotals,
            selectBasis,
            pinForPeriods: null,
            unifyRenames: true,
            namesFrom
        );
        if (current.Count == 0 || maxYears <= 0)
        {
            return new AxisSeries(null, [], []);
        }

        var periodEnds = current
            .Select(r => r.PeriodEnd)
            .Distinct()
            .OrderByDescending(d => d)
            .Take(maxYears)
            .OrderBy(d => d)
            .ToList();

        var members = PivotAxisMembers(current, periodEnds);
        var filtered = ArithmeticRollupMembers.Filter(members);
        if (selectBasis && exactTotals != null)
        {
            var shownNames = filtered
                .Select(member => XbrlMemberNames.Fold(member.Member))
                .ToHashSet(StringComparer.Ordinal);
            var shown = current
                .Where(row =>
                    periodEnds.Contains(row.PeriodEnd)
                    && shownNames.Contains(XbrlMemberNames.Fold(row.Member))
                )
                .ToList();
            var repaired = RepairFilingOverlaps(
                rows.Where(row => row.Unit == unit && axes.Contains(row.Axis)),
                shown,
                exactTotals
            );
            if (!ReferenceEquals(repaired, shown))
            {
                var previousNames = filtered.ToDictionary(
                    member => XbrlMemberNames.Fold(member.Member),
                    StringComparer.Ordinal
                );
                filtered = PivotAxisMembers(repaired, periodEnds)
                    .Select(member =>
                        previousNames.TryGetValue(
                            XbrlMemberNames.Fold(member.Member),
                            out var prior
                        )
                            ? member with
                            {
                                Member = prior.Member,
                                Label = prior.Label,
                            }
                            : member
                    )
                    .ToList();
            }
        }

        return new AxisSeries(unit, periodEnds, filtered) { JoinedNames = joinedNames };
    }

    private static List<AxisMemberSeries> PivotAxisMembers(
        List<DimensionalRevenueRow> rows,
        List<DateOnly> periodEnds
    )
    {
        var latest = periodEnds[^1];
        return rows.GroupBy(r => XbrlMemberNames.Fold(r.Member), StringComparer.Ordinal)
            .Select(g => new
            {
                Key = g.OrderByDescending(r => r.FiledDate)
                    .ThenByDescending(r => r.PeriodEnd)
                    .ThenBy(r => r.Member, StringComparer.Ordinal)
                    .First()
                    .Member,
                ByPeriod = g.GroupBy(r => r.PeriodEnd)
                    .ToDictionary(pg => pg.Key, pg => OrderRows(pg).First()),
            })
            .Select(m => new
            {
                m.Key,
                Latest = m.ByPeriod.TryGetValue(latest, out var latestRow)
                    ? latestRow.Value
                    : (decimal?)null,
                Values = periodEnds
                    .Select(p =>
                        m.ByPeriod.TryGetValue(p, out var row) ? row.Value : (decimal?)null
                    )
                    .ToList(),
                DocumentIdsByPeriod = periodEnds
                    .Select(p =>
                        m.ByPeriod.GetValueOrDefault(p)?.DocumentIds is { } ids
                            ? SourceIds(ids)
                            : null
                    )
                    .ToArray(),
                QualifiedByPeriod = periodEnds
                    .Select(p => m.ByPeriod.GetValueOrDefault(p)?.IsOperatingSegmentsQualified)
                    .ToArray(),
                FiledDatesByPeriod = periodEnds
                    .Select(p => m.ByPeriod.GetValueOrDefault(p)?.FiledDate)
                    .ToArray(),
                PeriodStarts = periodEnds
                    .Select(p =>
                        m.ByPeriod.TryGetValue(p, out var row) ? row.PeriodStart : (DateOnly?)null
                    )
                    .ToList(),
            })
            .Where(m => m.Values.Any(v => v.HasValue))
            .OrderByDescending(m => m.Latest ?? decimal.MinValue)
            .ThenBy(m => m.Key, StringComparer.Ordinal)
            .Select(m => new AxisMemberSeries(m.Key, Humanize(m.Key), m.Values, m.PeriodStarts)
            {
                DocumentIdsByPeriod = m.DocumentIdsByPeriod,
                QualifiedByPeriod = m.QualifiedByPeriod,
                FiledDatesByPeriod = m.FiledDatesByPeriod,
            })
            .ToList();
    }

    /// <summary>
    /// The derived margin axis: join the revenue and operating-income segment series by
    /// issuer member QName (under the fold), exact duration, and unit — never by display
    /// label or row position. Reported figures only: a missing leg or a non-positive
    /// revenue denominator yields no cell, and members/periods with no computable cell
    /// drop out entirely.
    /// </summary>
    public static AxisSeries BuildSegmentMarginSeries(AxisSeries revenue, AxisSeries income) =>
        BuildSegmentMarginSeries(revenue, income, [], []);

    /// <summary>
    /// Uses reported single-axis facts to omit margins whose latest alternative amounts conflict
    /// with the displayed pair. The displayed amounts and their source filings are preserved.
    /// </summary>
    public static AxisSeries BuildSegmentMarginSeries(
        AxisSeries revenue,
        AxisSeries income,
        IEnumerable<DimensionalRevenueRow> reportedRevenue,
        IEnumerable<DimensionalRevenueRow> reportedIncome
    )
    {
        if (
            revenue.Members.Count == 0
            || income.Members.Count == 0
            || !string.Equals(revenue.Unit, income.Unit, StringComparison.Ordinal)
        )
        {
            return new AxisSeries("%", [], []);
        }

        var revenueByTag = LatestReportedSegmentFacts(reportedRevenue, revenue.Unit, true);
        var incomeByTag = LatestReportedSegmentFacts(
            reportedIncome,
            income.Unit,
            false,
            revenue.JoinedNames
        );
        var revenueByCell = ReportedRowsByCell(reportedRevenue, revenue);
        var incomeByCell = ReportedRowsByCell(reportedIncome, income);
        var incomeByMember = income
            .Members.GroupBy(m => XbrlMemberNames.Fold(m.Member), StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.Count() == 1
                        ? g.Single()
                        : g.OrderBy(member => member.Member, StringComparer.Ordinal)
                            .ThenBy(
                                member => System.Text.Json.JsonSerializer.Serialize(member),
                                StringComparer.Ordinal
                            )
                            .First(),
                StringComparer.Ordinal
            );
        var incomePeriodIndex = income
            .PeriodEnds.Select((periodEnd, index) => (periodEnd, index))
            .ToDictionary(p => p.periodEnd, p => p.index);

        var members = new List<AxisMemberSeries>();
        var usedPeriods = new bool[revenue.PeriodEnds.Count];
        foreach (var revenueMember in revenue.Members)
        {
            var member = XbrlMemberNames.Fold(revenueMember.Member);
            if (!incomeByMember.TryGetValue(member, out var incomeMember))
            {
                continue;
            }

            var values = new List<decimal?>();
            var sources = new Guid[revenue.PeriodEnds.Count][];
            var bases = new bool?[revenue.PeriodEnds.Count];
            var starts = new DateOnly?[revenue.PeriodEnds.Count];
            var any = false;
            for (var i = 0; i < revenue.PeriodEnds.Count; i++)
            {
                decimal? margin = null;
                if (
                    incomePeriodIndex.TryGetValue(revenue.PeriodEnds[i], out var incomeIndex)
                    && revenueMember.PeriodStartAt(i) == incomeMember.PeriodStartAt(incomeIndex)
                    && revenueMember.Values[i] is { } revenueValue
                    && revenueValue > 0m
                    && incomeMember.Values[incomeIndex] is { } incomeValue
                    && !HasCurrentConflict(
                        member,
                        revenue.PeriodEnds[i],
                        revenueMember,
                        i,
                        incomeMember,
                        incomeIndex
                    )
                    && !OlderFilingDisagrees(
                        MarginLeg.At(revenueMember, i),
                        MarginLeg.At(incomeMember, incomeIndex),
                        revenueByCell[
                            (member, revenueMember.PeriodStartAt(i), revenue.PeriodEnds[i])
                        ],
                        incomeByCell[
                            (member, revenueMember.PeriodStartAt(i), revenue.PeriodEnds[i])
                        ]
                    )
                )
                {
                    margin = incomeValue / revenueValue * 100m;
                    starts[i] = revenueMember.PeriodStartAt(i);
                    var basis = revenueMember.QualifiedByPeriod?[i];
                    bases[i] = basis == incomeMember.QualifiedByPeriod?[incomeIndex] ? basis : null;
                    sources[i] = SourceIds(
                        (revenueMember.DocumentIdsByPeriod?[i] ?? []).Concat(
                            incomeMember.DocumentIdsByPeriod?[incomeIndex] ?? []
                        )
                    );
                    any = true;
                    usedPeriods[i] = true;
                }
                values.Add(margin);
            }

            if (any)
            {
                members.Add(
                    new AxisMemberSeries(
                        revenueMember.Member,
                        revenueMember.Label,
                        values,
                        [.. starts]
                    )
                    {
                        DocumentIdsByPeriod = sources,
                        QualifiedByPeriod = bases,
                    }
                );
            }
        }

        if (members.Count == 0)
        {
            return new AxisSeries("%", [], []);
        }

        bool HasCurrentConflict(
            string member,
            DateOnly end,
            AxisMemberSeries revenueMember,
            int revenueIndex,
            AxisMemberSeries incomeMember,
            int incomeIndex
        )
        {
            if (
                revenueMember.QualifiedByPeriod?[revenueIndex] is not bool revenueTag
                || incomeMember.QualifiedByPeriod?[incomeIndex] is not bool incomeTag
                || revenueTag == incomeTag
                || revenueMember.PeriodStartAt(revenueIndex) is not DateOnly start
            )
            {
                return false;
            }

            var revenueAlternative = revenueByTag.GetValueOrDefault(
                (member, start, end, incomeTag)
            );
            var incomeAlternative = incomeByTag.GetValueOrDefault((member, start, end, revenueTag));
            var currentRevenue =
                revenueAlternative != null
                && revenueAlternative.FiledDate >= revenueMember.FiledDatesByPeriod?[revenueIndex];
            var currentIncome =
                incomeAlternative != null
                && incomeAlternative.FiledDate >= incomeMember.FiledDatesByPeriod?[incomeIndex];

            // Either equally recent, equal amount gives the displayed pair a common qualifier.
            // Compare the latest fact per tag so a superseded equality cannot mask a conflict.
            if (
                (currentRevenue && revenueAlternative.Value == revenueMember.Values[revenueIndex])
                || (currentIncome && incomeAlternative.Value == incomeMember.Values[incomeIndex])
            )
            {
                return false;
            }
            return currentRevenue || currentIncome;
        }

        var keptIndexes = Enumerable
            .Range(0, revenue.PeriodEnds.Count)
            .Where(i => usedPeriods[i])
            .ToList();
        return new AxisSeries(
            "%",
            keptIndexes.Select(i => revenue.PeriodEnds[i]).ToList(),
            members
                .Select(m => new AxisMemberSeries(
                    m.Member,
                    m.Label,
                    keptIndexes.Select(i => m.Values[i]).ToList(),
                    keptIndexes.Select(i => m.PeriodStartAt(i)).ToList()
                )
                {
                    DocumentIdsByPeriod = keptIndexes
                        .Select(i => m.DocumentIdsByPeriod[i])
                        .ToArray(),
                    QualifiedByPeriod = keptIndexes.Select(i => m.QualifiedByPeriod[i]).ToArray(),
                })
                .ToList()
        );
    }

    private static Dictionary<
        (string Member, DateOnly? Start, DateOnly End, bool? Qualified),
        DimensionalRevenueRow
    > LatestReportedSegmentFacts(
        IEnumerable<DimensionalRevenueRow> rows,
        string unit,
        bool selectBasis,
        IReadOnlyDictionary<string, string> joinedNames = null
    )
    {
        var inUnit = rows.Where(row => row.Unit == unit && SegmentAxes.Contains(row.Axis)).ToList();
        // The displayed rows join names basis by basis for revenue, and income takes those names over;
        // the lookup must join the same names, or a conflicting amount filed under the older name
        // would go unseen.
        var unified = selectBasis
            ? UnifyAxisRows(inUnit, selectBasis)
            : XbrlMemberRenames.Carry(XbrlMemberRenames.Unify(inUnit), joinedNames);
        return unified
            .Where(row => row.IsOperatingSegmentsQualified.HasValue)
            .GroupBy(row =>
                (
                    XbrlMemberNames.Fold(row.Member),
                    row.PeriodStart,
                    row.PeriodEnd,
                    row.IsOperatingSegmentsQualified
                )
            )
            .ToDictionary(group => group.Key, group => OrderRows(group).First());
    }

    /// <summary>
    /// Display label from the XBRL member QName: ISO country members get their English
    /// name; everything else drops the Member suffix and spaces the PascalCase local
    /// name.
    /// </summary>
    public static string Humanize(string memberQName)
    {
        var colon = memberQName.IndexOf(':');
        var prefix = colon > 0 ? memberQName[..colon] : "";
        var local = colon > 0 ? memberQName[(colon + 1)..] : memberQName;

        if (prefix == "country")
        {
            try
            {
                return new RegionInfo(local).EnglishName;
            }
            catch (ArgumentException)
            {
                return local;
            }
        }

        if (local.EndsWith("Member", StringComparison.Ordinal) && local.Length > "Member".Length)
        {
            local = local[..^"Member".Length];
        }
        // The (?<!^[A-Z]) guard keeps a lone leading capital attached to the word
        // that follows: Apple's IPhoneMember reads "IPhone", never "I Phone".
        // Boundaries deeper in the name still split ("USSegment" → "US Segment").
        return Regex.Replace(
            local,
            "(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?<!^[A-Z])(?=[A-Z][a-z])",
            " "
        );
    }
}
