#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// Independent schemes of original reported members on one raw segment axis. They share
/// the same agreeing subtotal evidence and one optional comparison with consolidated income.
/// The unallocated amount is the exact consolidated value minus the reported subtotal.
/// </summary>
public sealed record ResolvedOperatingIncomeGroup(
    string Axis,
    IReadOnlyList<IReadOnlyList<DimensionalRevenueEvidence>> Schemes,
    IReadOnlyList<RevenueParentEvidence> SubtotalEvidence,
    IReadOnlyList<RevenueParentEvidence> ConsolidatedEvidence,
    decimal? UnallocatedAmount,
    RevenueResolutionReason? ComparisonDiagnostic
);
