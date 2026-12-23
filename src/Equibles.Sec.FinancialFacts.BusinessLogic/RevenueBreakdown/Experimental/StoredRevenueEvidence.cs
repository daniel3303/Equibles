#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// One company's stored facts for one measure as resolver evidence: each single-axis breakdown
/// fact, each two-axis cross-cut, and each consolidated or qualifier-scoped total they may
/// reconcile to. <see cref="CrossCuts"/> feed
/// <see cref="RevenueBreakdownResolver.ResolveWithDerivations"/>. <see cref="ReconcilingLines"/>
/// are the corporate and elimination lines beside the segments, for a reader to show; they are
/// never resolver evidence.
/// </summary>
public sealed record StoredRevenueEvidence(
    IReadOnlyList<DimensionalRevenueEvidence> Direct,
    IReadOnlyList<CrossCutRevenueEvidence> CrossCuts,
    IReadOnlyList<RevenueParentEvidence> Parents,
    IReadOnlyList<StoredReconcilingLine> ReconcilingLines
);
