using System.Collections.Immutable;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// History records the evidence available on the filing day for attribution. DestinationHistory
/// records it at AsOf for arithmetic. Re-evaluate with current inputs on every read. A finding
/// alone cannot authorize skipping a factor in a changed history.
/// </summary>
public sealed record SplitBasisEvaluation(
    int Version,
    SplitBasisFact Fact,
    DateOnly? HistoryFrom,
    DateOnly AsOf,
    ImmutableArray<SplitBasisFact> Dependencies,
    ImmutableArray<SplitBasisRow> History,
    ImmutableArray<SplitBasisRow> DestinationHistory,
    ImmutableArray<SplitBasisFinding> Findings,
    FactSplitRestatement Restatement
)
{
    public DateOnly KnownOn => Fact.FiledDate;
    public decimal? ArithmeticValue => Restatement.Unresolved ? null : Restatement.Value;
}
