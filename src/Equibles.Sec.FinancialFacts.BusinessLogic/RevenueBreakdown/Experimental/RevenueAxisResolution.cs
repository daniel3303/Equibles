#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>Resolved schemes and diagnostics for unused occurrences on the opt-in path.</summary>
public sealed record RevenueAxisResolution(
    IReadOnlyList<ResolvedRevenueAxisScheme> Schemes,
    IReadOnlyList<RevenueEvidenceDiagnostic<DimensionalRevenueEvidence>> DirectDiagnostics,
    IReadOnlyList<RevenueEvidenceDiagnostic<CrossCutRevenueEvidence>> CrossCutDiagnostics,
    IReadOnlyList<RevenueEvidenceDiagnostic<RevenueParentEvidence>> ParentDiagnostics
);
