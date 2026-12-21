#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// One company's stored revenue facts as resolver evidence: each single-axis breakdown fact,
/// and each consolidated or qualifier-scoped total it may reconcile to.
/// </summary>
public sealed record StoredRevenueEvidence(
    IReadOnlyList<DimensionalRevenueEvidence> Direct,
    IReadOnlyList<RevenueParentEvidence> Parents
);
