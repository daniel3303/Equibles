#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// One company's stored revenue facts as resolver evidence: each single-axis breakdown fact, each
/// two-axis cross-cut, and each consolidated or qualifier-scoped total they may reconcile to.
/// <see cref="CrossCuts"/> feed <see cref="RevenueBreakdownResolver.ResolveWithDerivations"/>.
/// </summary>
public sealed record StoredRevenueEvidence(
    IReadOnlyList<DimensionalRevenueEvidence> Direct,
    IReadOnlyList<CrossCutRevenueEvidence> CrossCuts,
    IReadOnlyList<RevenueParentEvidence> Parents
);
