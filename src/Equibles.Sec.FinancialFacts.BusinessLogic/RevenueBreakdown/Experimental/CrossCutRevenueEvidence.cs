namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// An experimental cross-cut row. The two dimension indices retain the caller's
/// A/B orientation, and <paramref name="ConceptRank"/> carries the caller's alias order.
/// Both zero-based indices refer to dimensions on the same reported fact.
/// </summary>
public sealed record CrossCutRevenueEvidence(
    RevenueFactEvidence Fact,
    int DimensionIndexA = 0,
    int DimensionIndexB = 1,
    int ConceptRank = 0
)
{
    /// <summary>Projects both selected dimensions and the fact's legacy row values.</summary>
    /// <exception cref="InvalidOperationException">
    /// The fact's dimensions are unknown, an index is out of range, a selected entry is null,
    /// or both indices select the same entry.
    /// </exception>
    public CrossCutRevenueRow ToLegacy()
    {
        if (DimensionIndexA == DimensionIndexB)
            throw new InvalidOperationException(
                $"Fact '{Fact.InputId}' dimension index {DimensionIndexA} is selected twice."
            );

        var a = Fact.SelectDimension(DimensionIndexA);
        var b = Fact.SelectDimension(DimensionIndexB);
        return new CrossCutRevenueRow(
            a.Axis,
            a.Member,
            b.Axis,
            b.Member,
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
