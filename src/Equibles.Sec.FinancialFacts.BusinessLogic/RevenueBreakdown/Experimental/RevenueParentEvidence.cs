namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// A reported parent for the experimental breakdown API. A scoped subtotal retains its
/// source scope through the dimensions on <paramref name="Fact"/>.
/// </summary>
public sealed record RevenueParentEvidence(RevenueFactEvidence Fact, RevenueParentScope Scope);
