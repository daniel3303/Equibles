#nullable enable

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// A stored corporate, elimination or other reconciling line: a fact on a consolidation-items
/// axis whose member is not the operating-segments qualifier. It keeps its reported sign and is
/// never a breakdown member nor part of any sum; <see cref="Axis"/> and <see cref="Member"/> name
/// the pair that makes it one.
/// </summary>
public sealed record StoredReconcilingLine(RevenueFactEvidence Fact, string Axis, string Member);
