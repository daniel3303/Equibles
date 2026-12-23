namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown;

/// <summary>Consolidated facts indexed by exact span and unit, in concept preference order.</summary>
public sealed class RevenueBreakdownTotals(IEnumerable<ConsolidatedRevenueRow> rows)
{
    private readonly Dictionary<
        (DateOnly? Start, DateOnly End, string Unit),
        ConsolidatedRevenueRow[]
    > _bySpan = rows.GroupBy(row => (row.PeriodStart, row.PeriodEnd, row.Unit))
        .ToDictionary(
            group => group.Key,
            group => Order(group).DistinctBy(row => (row.ConceptRank, row.ConceptId)).ToArray()
        );

    public IReadOnlyList<ConsolidatedRevenueRow> ForSpan(
        DateOnly? start,
        DateOnly end,
        string unit
    ) => _bySpan.GetValueOrDefault((start, end, unit)) ?? [];

    internal IEnumerable<ConsolidatedRevenueRow> PreferredByUnit(DateOnly? start, DateOnly end) =>
        _bySpan
            .Where(entry => entry.Key.Start == start && entry.Key.End == end)
            .Select(entry => entry.Value[0]);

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
