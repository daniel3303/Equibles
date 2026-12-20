#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// Resolved operating-income groups and one diagnostic per unused input occurrence.
/// </summary>
public sealed record OperatingIncomeBreakdownResolution(
    IReadOnlyList<ResolvedOperatingIncomeGroup> Groups,
    IReadOnlyList<RevenueEvidenceDiagnostic<DimensionalRevenueEvidence>> DirectDiagnostics,
    IReadOnlyList<RevenueEvidenceDiagnostic<RevenueParentEvidence>> ParentDiagnostics
);
