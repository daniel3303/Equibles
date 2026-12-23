#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// Direct schemes and the reasons for each unused direct or parent occurrence.
/// A parent used in multiple schemes is included as evidence in each scheme.
/// </summary>
public sealed record RevenueBreakdownResolution(
    IReadOnlyList<ResolvedRevenueScheme> Schemes,
    IReadOnlyList<RevenueEvidenceDiagnostic<DimensionalRevenueEvidence>> DirectDiagnostics,
    IReadOnlyList<RevenueEvidenceDiagnostic<RevenueParentEvidence>> ParentDiagnostics
);
