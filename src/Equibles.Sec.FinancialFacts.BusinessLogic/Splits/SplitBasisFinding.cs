using System.Collections.Immutable;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>The complete row set identifies the economic event even when a sibling listing supplied it.</summary>
public sealed record SplitBasisFinding(
    SplitBasisOutcome Outcome,
    string Reason,
    ImmutableArray<SplitBasisRow> Event
);
