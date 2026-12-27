namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// An experimental direct breakdown row. <paramref name="DimensionIndex"/> selects the caller's
/// breakdown axis from the fact's raw dimensions by zero-based index.
/// <paramref name="ConceptRank"/> carries the caller's alias order for legacy projection.
/// </summary>
public sealed record DimensionalRevenueEvidence(
    RevenueFactEvidence Fact,
    int DimensionIndex = 0,
    int ConceptRank = 0
)
{
    /// <summary>Projects the selected dimension and the fact's legacy row values.</summary>
    /// <exception cref="InvalidOperationException">
    /// The fact's dimensions are unknown, the index is out of range, or the selected entry is null.
    /// </exception>
    public DimensionalRevenueRow ToLegacy()
    {
        var dimension = Fact.SelectDimension(DimensionIndex);
        return new DimensionalRevenueRow(
            dimension.Axis,
            dimension.Member,
            Fact.PeriodEnd,
            Fact.Value,
            Fact.Unit,
            Fact.FiledDate,
            Fact.PeriodStart,
            Fact.FiscalYear,
            ConceptRank
        )
        {
            IsOperatingSegmentsQualified = Fact.Dimensions?.Any(dimension =>
                dimension != null
                && RevenueBreakdownCore.QualifierAxes.Contains(dimension.Axis)
                && RevenueBreakdownCore.QualifierMembers.Contains(dimension.Member)
            ),
        };
    }
}
