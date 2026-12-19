namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// One independently reconciled set of reported members on the raw axis, with all agreeing
/// parent evidence for its filing, period, unit, concept and residual dimensional context.
/// </summary>
public sealed record ResolvedRevenueScheme(
    string Axis,
    IReadOnlyList<DimensionalRevenueEvidence> Members,
    IReadOnlyList<RevenueParentEvidence> Parents
);
