namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// Experimental provenance for a cell at the zero-based member and period indices. The
/// source facts retain their supplied order and can accompany a numeric value or a gap.
/// An empty source list records a cell for which the caller supplied zero source facts.
/// </summary>
public sealed record RevenueSeriesCellEvidence(
    int MemberIndex,
    int PeriodIndex,
    IReadOnlyList<RevenueFactEvidence> Sources
);
