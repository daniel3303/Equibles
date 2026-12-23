#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>A raw member and its actual contributing fact or cross-cut legs.</summary>
public sealed record ResolvedRevenueMember(
    string Member,
    decimal Value,
    DimensionalRevenueEvidence? Direct,
    IReadOnlyList<CrossCutRevenueEvidence> CrossCuts
);
