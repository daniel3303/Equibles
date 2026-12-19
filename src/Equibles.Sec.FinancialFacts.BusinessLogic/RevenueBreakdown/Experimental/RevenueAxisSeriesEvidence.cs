#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// An experimental axis series with optional caller-supplied cell provenance.
/// <paramref name="Series"/> owns the values, period starts and display order.
/// <paramref name="Cells"/> can cover any subset of the displayed cells.
/// </summary>
public sealed record RevenueAxisSeriesEvidence(
    AxisSeries Series,
    IReadOnlyList<RevenueSeriesCellEvidence>? Cells = null
)
{
    /// <summary>Returns the original legacy series, including its lists and gaps.</summary>
    public AxisSeries ToLegacy() => Series;
}
