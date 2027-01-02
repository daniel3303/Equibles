namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

public static partial class RevenueBreakdownCore
{
    /// <summary>Pins one unit for the axis and resolves its cells before the consumer limits the report's periods.</summary>
    public static (string Unit, List<DimensionalRevenueRow> Rows) SelectAxisRows(
        IEnumerable<DimensionalRevenueRow> rows,
        string[] axes,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals,
        RevenueBreakdownTotals exactTotals = null,
        bool selectBasis = true,
        IReadOnlyCollection<DateOnly> pinForPeriods = null,
        bool unifyRenames = true
    )
    {
        var selection = SelectAxis(
            rows,
            axes,
            totals,
            exactTotals,
            selectBasis,
            pinForPeriods,
            unifyRenames,
            namesFrom: null
        );
        return (
            selection.Unit,
            selectBasis
                ? RepairFilingOverlaps(
                    rows.Where(row => row.Unit == selection.Unit && axes.Contains(row.Axis)),
                    selection.Rows,
                    exactTotals
                )
                : selection.Rows
        );
    }

    private static (
        string Unit,
        List<DimensionalRevenueRow> Rows,
        IReadOnlyDictionary<string, string> JoinedNames
    ) SelectAxis(
        IEnumerable<DimensionalRevenueRow> rows,
        string[] axes,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals,
        RevenueBreakdownTotals exactTotals,
        bool selectBasis,
        IReadOnlyCollection<DateOnly> pinForPeriods,
        bool unifyRenames,
        AxisSeries namesFrom
    )
    {
        var axisRows = rows.Where(row => axes.Contains(row.Axis)).ToList();
        var pinRows =
            pinForPeriods == null
                ? axisRows
                : axisRows.Where(row => pinForPeriods.Contains(row.PeriodEnd)).ToList();
        if (pinRows.Count == 0)
        {
            return (null, [], new Dictionary<string, string>());
        }

        var unit = PinUnit(pinRows, exactTotals);
        var inUnit = axisRows.Where(row => row.Unit == unit).ToList();
        var unified = unifyRenames ? UnifyAxisRows(inUnit, selectBasis).ToList() : inUnit;
        if (namesFrom != null)
        {
            unified = XbrlMemberRenames.Carry(unified, namesFrom.JoinedNames);
        }
        var selected = SelectColumns(unified, unit, totals, exactTotals, selectBasis);

        // The existing series has one slot per period end. If several exact spans end together, retain
        // the latest-filed span for the whole column so no two cells in that slot describe different durations.
        return (
            unit,
            selected
                .GroupBy(row => row.PeriodEnd)
                .SelectMany(period =>
                    period
                        .GroupBy(row => row.PeriodStart)
                        .OrderByDescending(span => span.Max(row => row.FiledDate))
                        .ThenByDescending(span => span.Count())
                        .ThenByDescending(span => span.Key)
                        .First()
                )
                .ToList(),
            inUnit
                .Zip(unified)
                .Where(pair =>
                    XbrlMemberNames.Fold(pair.First.Member)
                    != XbrlMemberNames.Fold(pair.Second.Member)
                )
                .GroupBy(
                    pair => XbrlMemberNames.Fold(pair.First.Member),
                    pair => pair.Second.Member,
                    StringComparer.Ordinal
                )
                .ToDictionary(names => names.Key, names => names.First(), StringComparer.Ordinal)
        );
    }

    private static IEnumerable<DimensionalRevenueRow> UnifyAxisRows(
        List<DimensionalRevenueRow> inUnit,
        bool selectBasis
    )
    {
        // Rank is meaningful within a basis, so each basis hands the rename proof its own amount.
        var proofRows = inUnit
            .GroupBy(row =>
                (
                    XbrlMemberNames.Fold(row.Member),
                    row.PeriodStart,
                    row.PeriodEnd,
                    row.FiledDate,
                    selectBasis ? row.IsOperatingSegmentsQualified : null
                )
            )
            .SelectMany(group =>
            {
                if (!selectBasis)
                {
                    return OrderRows(group).Take(1);
                }
                var rank = group.Min(row => row.ConceptRank);
                return group.Where(row => row.ConceptRank == rank);
            })
            .ToList();
        var renamed = XbrlMemberRenames.Unify(proofRows, compareByBasis: selectBasis);
        var aliases = proofRows
            .Zip(renamed)
            .Where(pair => pair.First.Member != pair.Second.Member)
            .GroupBy(pair => XbrlMemberNames.Fold(pair.First.Member), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(pair => pair.Second.Member).Distinct().Single(),
                StringComparer.Ordinal
            );
        return inUnit.Select(row =>
            aliases.TryGetValue(XbrlMemberNames.Fold(row.Member), out var member)
                ? row with
                {
                    Member = member,
                }
                : row
        );
    }

    private static string PinUnit(
        List<DimensionalRevenueRow> rows,
        RevenueBreakdownTotals exactTotals
    )
    {
        var newest = rows.Max(row => row.FiledDate);
        var filing = rows.Where(row => row.FiledDate == newest).ToList();
        var latestEnd = filing.Max(row => row.PeriodEnd);
        var latestStart = filing
            .Where(row => row.PeriodEnd == latestEnd)
            .Max(row => row.PeriodStart);
        var units = filing.GroupBy(row => row.Unit, StringComparer.Ordinal).ToList();
        if (units.Count == 1)
        {
            return units[0].Key;
        }
        var preferredTotals = exactTotals?.PreferredByUnit(latestStart, latestEnd).ToList() ?? [];
        if (preferredTotals.Count > 0)
        {
            var preferred = RevenueBreakdownTotals.Order(preferredTotals).First();
            var tiedUnits = units.Select(unit => unit.Key).ToHashSet(StringComparer.Ordinal);
            var preferredUnits = preferredTotals
                .Where(total =>
                    total.ConceptRank == preferred.ConceptRank
                    && total.FiledDate == preferred.FiledDate
                    && tiedUnits.Contains(total.Unit)
                )
                .ToList();
            if (preferredUnits.Count == 1)
            {
                return preferredUnits[0].Unit;
            }
        }
        return units
            .OrderByDescending(unit =>
                unit.Select(row => (row.PeriodStart, row.PeriodEnd)).Distinct().Count()
            )
            .ThenByDescending(unit =>
                unit.Where(row => row.PeriodEnd == latestEnd && row.PeriodStart == latestStart)
                    .Select(row => XbrlMemberNames.Fold(row.Member))
                    .Distinct(StringComparer.Ordinal)
                    .Count()
            )
            .ThenBy(unit => unit.Key, StringComparer.Ordinal)
            .First()
            .Key;
    }

    private static List<DimensionalRevenueRow> SelectColumns(
        IEnumerable<DimensionalRevenueRow> rows,
        string unit,
        IReadOnlyDictionary<(DateOnly PeriodEnd, string Unit), IReadOnlyList<decimal>> totals,
        RevenueBreakdownTotals exactTotals,
        bool selectBasis
    )
    {
        var columns = rows.Where(row => row.Unit == unit)
            .GroupBy(row => (Start: row.PeriodStart, End: row.PeriodEnd))
            .OrderBy(group => group.Key.End)
            .ThenBy(group => group.Key.Start)
            .Select(group =>
            {
                var stated = exactTotals?.ForSpan(group.Key.Start, group.Key.End, unit);
                var candidates =
                    stated == null
                        ? totals?.GetValueOrDefault((group.Key.End, unit)) ?? []
                        : stated.Select(row => row.Value).ToArray();
                return BuildColumn(group, candidates, stated?.FirstOrDefault()?.Value, selectBasis);
            })
            .ToList();

        // Only a direct reconciliation can teach the default for another period.
        var decisions = columns
            .Select(column => column.ReconciledBasis)
            .OfType<bool>()
            .Distinct()
            .ToList();
        var inferred = decisions.Count == 1 && decisions[0];
        return columns
            .SelectMany(column =>
                CollapseOverlappingSchemes(
                    PickCells(column, inferred, decisions.Count != 1),
                    column.TotalCandidates
                )
            )
            .ToList();
    }

    private static List<DimensionalRevenueRow> PickCells(
        BasisColumn column,
        bool inferred,
        bool isDefault
    )
    {
        if (column.RejectedBasis is bool rejected)
        {
            return column.Cells.Select(cell => cell.Pick(!rejected, true)).ToList();
        }
        if (column.ReconciledBasis is bool reconciled)
        {
            return column.Cells.Select(cell => cell.Pick(reconciled, true)).ToList();
        }
        var winners = column.Cells.Select(cell => cell.Pick(inferred, false)).ToList();
        return isDefault ? AlignCarriedCells(column, winners) : winners;
    }

    // The bare default has no evidence behind it. When the filing a carried member comes from also states
    // another shown amount as its qualified figure, the column is on that basis and the member's bare figure
    // would count sales between segments twice. A member shown only bare means the column is not.
    private static List<DimensionalRevenueRow> AlignCarriedCells(
        BasisColumn column,
        List<DimensionalRevenueRow> winners
    )
    {
        var latest = winners.Max(row => row.FiledDate);
        return column
            .Cells.Select(
                (cell, index) =>
                {
                    var winner = winners[index];
                    var qualified = cell.Pick(true, false);
                    if (
                        winner.FiledDate == latest
                        || winner.IsOperatingSegmentsQualified != false
                        || qualified.IsOperatingSegmentsQualified != true
                        || column.Cells.Any(other => other is { Bare: not null, Qualified: null })
                    )
                    {
                        return winner;
                    }
                    var filing = BuildCells(
                        column.Rows.Where(row => row.FiledDate == winner.FiledDate),
                        true
                    );
                    return filing.Any(stated => StatesShownAmountOnlyQualified(stated, index))
                        ? qualified
                        : winner;
                }
            )
            .ToList();

        // An amount the filing states on both bases tells nothing about which one the column uses.
        bool StatesShownAmountOnlyQualified(BasisCell stated, int index)
        {
            var member = XbrlMemberNames.Fold(stated.Fallback.Member);
            var shown = winners.FindIndex(row => XbrlMemberNames.Fold(row.Member) == member);
            return shown >= 0
                && shown != index
                && stated.Qualified?.Value == winners[shown].Value
                && stated.Bare?.Value != winners[shown].Value;
        }
    }

    private static BasisColumn BuildColumn(
        IEnumerable<DimensionalRevenueRow> rows,
        IReadOnlyList<decimal> candidates,
        decimal? preferred,
        bool selectBasis
    )
    {
        var latest = rows.Max(row => row.FiledDate);
        var latestCells = BuildCells(rows.Where(row => row.FiledDate == latest), selectBasis);
        var latestBare = latestCells.Sum(cell => cell.Pick(false, false).Value);
        var latestQualified = latestCells.Sum(cell => cell.Pick(true, false).Value);
        var complete = candidates.Any(total =>
            Reconciles(latestBare, total) || Reconciles(latestQualified, total)
        );
        var latestMembers = rows.Where(row => row.FiledDate == latest)
            .Select(row => XbrlMemberNames.Fold(row.Member))
            .ToHashSet(StringComparer.Ordinal);
        var cells = BuildCells(
            complete
                ? rows.Where(row => latestMembers.Contains(XbrlMemberNames.Fold(row.Member)))
                : rows,
            selectBasis
        );
        var rejected = RejectedBasis(cells);
        bool? reconciled = null;
        if (selectBasis && preferred is decimal total)
        {
            var counted = WithoutSubtotalsOfPairs(cells);
            var bare =
                rejected != false
                && Reconciles(counted.Sum(cell => cell.Pick(false, true).Value), total);
            var qualified =
                rejected != true
                && Reconciles(counted.Sum(cell => cell.Pick(true, true).Value), total);
            if (bare != qualified)
            {
                reconciled = qualified;
            }
        }
        return new(cells, reconciled, rejected, candidates, rows);
    }

    // A subtotal stated on one basis only would count in the trial sums of both, and could carry the other
    // basis' placeholders to the total. It must equal all the paired members together: a member that equals
    // one of them, or only some, may be a line of its own.
    private static List<BasisCell> WithoutSubtotalsOfPairs(List<BasisCell> cells)
    {
        var paired = cells.Where(cell => cell is { Bare: not null, Qualified: not null }).ToList();
        var bare = paired.Select(cell => cell.Bare.Value).Where(value => value != 0m).ToList();
        var qualified = paired
            .Select(cell => cell.Qualified.Value)
            .Where(value => value != 0m)
            .ToList();
        return cells
            .Where(cell =>
                cell switch
                {
                    { Bare: { } stated, Qualified: null } => !IsSubtotal(stated.Value, bare),
                    { Bare: null, Qualified: { } stated } => !IsSubtotal(stated.Value, qualified),
                    _ => true,
                }
            )
            .ToList();

        static bool IsSubtotal(decimal amount, List<decimal> parts) =>
            amount > 0m && parts.Count >= 2 && Reconciles(parts.Sum(), amount);
    }

    // Some filers tag a zero placeholder on one basis beside every real amount on the other. Such a basis can
    // still reach the total through a subtotal member, so no later step may choose it or learn from it.
    private static bool? RejectedBasis(List<BasisCell> cells)
    {
        var paired = cells.Where(cell => cell is { Bare: not null, Qualified: not null }).ToList();
        if (
            paired.All(cell => cell.Bare.Value == 0m)
            && paired.Count(cell => cell.Qualified.Value != 0m) >= 2
        )
        {
            return false;
        }
        if (
            paired.All(cell => cell.Qualified.Value == 0m)
            && paired.Count(cell => cell.Bare.Value != 0m) >= 2
        )
        {
            return true;
        }
        return null;
    }

    private static List<BasisCell> BuildCells(
        IEnumerable<DimensionalRevenueRow> rows,
        bool selectBasis
    ) =>
        rows.GroupBy(row => XbrlMemberNames.Fold(row.Member), StringComparer.Ordinal)
            .OrderBy(member => member.Key, StringComparer.Ordinal)
            .Select(member =>
            {
                // A restatement supersedes every older basis and concept for this member and span.
                var latest = member.Max(row => row.FiledDate);
                var ordered = OrderRows(member.Where(row => row.FiledDate == latest)).ToList();
                var fallback = ordered[0];
                if (!selectBasis || fallback.IsOperatingSegmentsQualified == null)
                {
                    return new BasisCell(fallback, null, null);
                }
                return new BasisCell(
                    fallback,
                    ordered.Find(row => row.IsOperatingSegmentsQualified == false),
                    ordered.Find(row => row.IsOperatingSegmentsQualified == true)
                );
            })
            .ToList();

    private static bool Reconciles(decimal sum, decimal total) =>
        total != 0m && Math.Abs(sum - total) <= Math.Abs(total) * ReconciliationTolerance;

    // Prefer the latest filing and its best concept. The remaining fields break storage ties without input order.
    private static IOrderedEnumerable<DimensionalRevenueRow> OrderRows(
        IEnumerable<DimensionalRevenueRow> rows
    ) =>
        rows.OrderByDescending(row => row.FiledDate)
            .ThenBy(row => row.ConceptRank)
            .ThenBy(row => row.IsOperatingSegmentsQualified)
            .ThenBy(row => row.Member, StringComparer.Ordinal)
            .ThenBy(row => row.Axis, StringComparer.Ordinal)
            .ThenBy(row => row.PeriodStart)
            .ThenBy(row => row.PeriodEnd)
            .ThenBy(row => row.Unit, StringComparer.Ordinal)
            .ThenByDescending(row => row.FiscalYear)
            .ThenBy(row => row.Value)
            .ThenBy(
                row => row.DocumentIds == null ? null : string.Join(",", row.DocumentIds),
                StringComparer.Ordinal
            );

    private sealed record BasisColumn(
        List<BasisCell> Cells,
        bool? ReconciledBasis,
        bool? RejectedBasis,
        IReadOnlyList<decimal> TotalCandidates,
        IEnumerable<DimensionalRevenueRow> Rows
    );

    private sealed record BasisCell(
        DimensionalRevenueRow Fallback,
        DimensionalRevenueRow Bare,
        DimensionalRevenueRow Qualified
    )
    {
        public DimensionalRevenueRow Pick(bool preferQualified, bool allowRankOverride)
        {
            if (
                Bare == null
                || Qualified == null
                || (!allowRankOverride && Bare.ConceptRank != Qualified.ConceptRank)
            )
            {
                return Fallback;
            }
            return preferQualified ? Qualified : Bare;
        }
    }
}
