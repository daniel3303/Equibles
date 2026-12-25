namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

public static partial class RevenueBreakdownCore
{
    // In percentage points: a margin this far from the older filing's own is not shown.
    private const decimal OlderFilingTolerance = 1m;

    // One side of a displayed margin.
    private sealed record MarginLeg(
        decimal Value,
        DateOnly? FiledDate,
        bool? Qualified,
        Guid[] DocumentIds
    )
    {
        public static MarginLeg At(AxisMemberSeries member, int index) =>
            new(
                member.Values[index].Value,
                member.FiledDatesByPeriod?[index],
                member.QualifiedByPeriod?[index],
                member.DocumentIdsByPeriod?[index] ?? []
            );

        // The day alone decides only where one side names no document: two filings can share a day.
        public bool ComesFromSameFiling(DateOnly? filedDate, Guid[] documentIds) =>
            DocumentIds.Length > 0 && documentIds is { Length: > 0 }
                ? DocumentIds.Intersect(documentIds).Any()
                : FiledDate == filedDate;
    }

    /// <summary>
    /// Whether a displayed margin takes its two amounts from filings of different dates while the older
    /// filing states both, and its own margin is a point or more away. False where that filing cannot tell.
    /// </summary>
    private static bool OlderFilingDisagrees(
        MarginLeg revenue,
        MarginLeg income,
        IEnumerable<DimensionalRevenueRow> reportedRevenue,
        IEnumerable<DimensionalRevenueRow> reportedIncome
    )
    {
        if (
            revenue.FiledDate == null
            || income.FiledDate == null
            || revenue.FiledDate == income.FiledDate
            || revenue.ComesFromSameFiling(income.FiledDate, income.DocumentIds)
        )
        {
            return false;
        }

        var incomeIsOlder = income.FiledDate < revenue.FiledDate;
        var (older, newer) = incomeIsOlder ? (income, revenue) : (revenue, income);
        // On either side, an amount added up from several filings belongs to none of them, and one without a
        // known basis may mix both: neither can be compared with a single filing's own pair.
        if (
            older.DocumentIds.Length > 1
            || newer.DocumentIds.Length > 1
            || older.Qualified == null
            || newer.Qualified is not bool basis
        )
        {
            return false;
        }

        var stated = (incomeIsOlder ? reportedRevenue : reportedIncome)
            .Where(row => older.ComesFromSameFiling(row.FiledDate, row.DocumentIds))
            .ToList();
        // A filer can restate a line on the other basis, so that amount serves where the filing has no other.
        var other = Pick(basis) ?? Pick(!basis);
        if (other == null)
        {
            return false;
        }

        var (ownRevenue, ownIncome) = incomeIsOlder
            ? (other.Value, income.Value)
            : (revenue.Value, other.Value);
        return ownRevenue > 0m
            && Math.Abs(ownIncome / ownRevenue * 100m - income.Value / revenue.Value * 100m)
                >= OlderFilingTolerance;

        DimensionalRevenueRow Pick(bool qualified) =>
            OrderRows(stated.Where(row => row.IsOperatingSegmentsQualified == qualified))
                .FirstOrDefault();
    }

    // Every reported amount of a cell, under the name its own table shows. Older filings stay in.
    private static ILookup<
        (string Member, DateOnly? Start, DateOnly End),
        DimensionalRevenueRow
    > ReportedRowsByCell(IEnumerable<DimensionalRevenueRow> rows, AxisSeries shown) =>
        rows.Where(row =>
                row.Unit == shown.Unit && row.PeriodStart != null && SegmentAxes.Contains(row.Axis)
            )
            .Select(row =>
                shown.JoinedNames.TryGetValue(XbrlMemberNames.Fold(row.Member), out var member)
                    ? row with
                    {
                        Member = member,
                    }
                    : row
            )
            .ToLookup(row => (XbrlMemberNames.Fold(row.Member), row.PeriodStart, row.PeriodEnd));
}
