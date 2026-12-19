#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>The reason for an unresolved input occurrence, with its original evidence.</summary>
public sealed record RevenueEvidenceDiagnostic<T>(T? Evidence, RevenueResolutionReason Reason)
    where T : class;
