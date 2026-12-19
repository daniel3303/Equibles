#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// One reconciled scheme on the raw target axis. Partner metadata is present when the scheme
/// uses cross-cut evidence.
/// </summary>
public sealed record ResolvedRevenueAxisScheme(
    string Axis,
    IReadOnlyList<ResolvedRevenueMember> Members,
    IReadOnlyList<RevenueParentEvidence> Parents,
    string? PartnerAxis,
    RevenueAxisFamily? PartnerFamily
);
