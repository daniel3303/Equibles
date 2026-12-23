namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// Raw observations for one shared exact span. Both flags can be set when reconciled
/// observations agree and another observation gives a different value for the same span.
/// </summary>
public sealed record RevenueRenameOverlap(
    DateOnly Start,
    DateOnly End,
    IReadOnlyList<RevenueRenameObservation> First,
    IReadOnlyList<RevenueRenameObservation> Second,
    bool HasPositiveMatch,
    bool HasContradiction
);
