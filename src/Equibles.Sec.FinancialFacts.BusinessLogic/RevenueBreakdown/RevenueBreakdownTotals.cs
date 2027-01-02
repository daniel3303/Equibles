namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

/// <summary>Consolidated facts indexed by exact span and unit, in concept preference order.</summary>
public sealed class RevenueBreakdownTotals(
    IEnumerable<ConsolidatedRevenueRow> rows,
    IEnumerable<DimensionalRevenueRow> segmentReconciliation = null
)
{
    private readonly Dictionary<
        (DateOnly? Start, DateOnly End, string Unit),
        (ConsolidatedRevenueRow[] Preferred, ConsolidatedRevenueRow[] All)
    > _bySpan = rows.GroupBy(row => (row.PeriodStart, row.PeriodEnd, row.Unit))
        .ToDictionary(
            group => group.Key,
            group =>
            {
                var all = Order(group).ToArray();
                return (all.DistinctBy(row => (row.ConceptRank, row.ConceptId)).ToArray(), all);
            }
        );

    public IReadOnlyList<ConsolidatedRevenueRow> ForSpan(
        DateOnly? start,
        DateOnly end,
        string unit
    ) => _bySpan.GetValueOrDefault((start, end, unit)).Preferred ?? [];

    internal IEnumerable<ConsolidatedRevenueRow> ForFiling(DimensionalRevenueRow member) =>
        (
            _bySpan.GetValueOrDefault((member.PeriodStart, member.PeriodEnd, member.Unit)).All ?? []
        ).Where(total =>
            total.FiledDate == member.FiledDate && total.DocumentId == member.DocumentIds[0]
        );

    private readonly ILookup<Guid, DimensionalRevenueRow> _segmentReconciliation = (
        segmentReconciliation ?? []
    )
        .Where(row =>
            row.DocumentIds is [var id]
            && id != Guid.Empty
            && RevenueBreakdownCore.QualifierAxes.Contains(row.Axis)
            && !RevenueBreakdownCore.QualifierMembers.Contains(row.Member)
        )
        .ToLookup(row => row.DocumentIds[0]);

    internal IEnumerable<DimensionalRevenueRow> SegmentReconciliationFor(
        DimensionalRevenueRow row
    ) =>
        _segmentReconciliation[row.DocumentIds[0]]
            .Where(other =>
                other.PeriodStart == row.PeriodStart
                && other.PeriodEnd == row.PeriodEnd
                && other.Unit == row.Unit
                && other.FiledDate == row.FiledDate
                && other.ConceptRank == row.ConceptRank
                && other.Axis
                    == (
                        row.Axis == RevenueBreakdownCore.SegmentAxes[0]
                            ? RevenueBreakdownCore.ConsolidationItemsAxis
                            : RevenueBreakdownCore.QualifierAxes[1]
                    )
            );

    internal IEnumerable<ConsolidatedRevenueRow> PreferredByUnit(DateOnly? start, DateOnly end) =>
        _bySpan
            .Where(entry => entry.Key.Start == start && entry.Key.End == end)
            .Select(entry => entry.Value.Preferred[0]);

    // Dates and ranks have accounting significance. The remaining fields only make duplicate stored facts reproducible.
    public static IOrderedEnumerable<ConsolidatedRevenueRow> Order(
        IEnumerable<ConsolidatedRevenueRow> rows
    ) =>
        rows.OrderBy(row => row.ConceptRank)
            .ThenByDescending(row => row.FiledDate)
            .ThenBy(row => row.ConceptId)
            .ThenByDescending(row => row.PeriodStart)
            .ThenBy(row => row.PeriodEnd)
            .ThenBy(row => row.Unit, StringComparer.Ordinal)
            .ThenBy(row => row.Value)
            .ThenBy(row => row.DocumentId)
            .ThenBy(row => row.FactId);
}
