namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>Observations on both sides sharing a filing key, across all reported spans.</summary>
public sealed record RevenueRenameCoFiling(
    IReadOnlyList<RevenueRenameObservation> First,
    IReadOnlyList<RevenueRenameObservation> Second
);
