#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// Evidence for two raw spellings. Accepted pairs share their component's representative.
/// For a blocked pair, inspect the conflicting pairs in the same connected component.
/// </summary>
public sealed record RevenueRenamePairEvidence(
    string FirstMember,
    string SecondMember,
    IReadOnlyList<RevenueRenameOverlap> Overlaps,
    IReadOnlyList<RevenueRenameCoFiling> CoFilings,
    RevenueRenameDecision Decision,
    string? Representative = null
);
