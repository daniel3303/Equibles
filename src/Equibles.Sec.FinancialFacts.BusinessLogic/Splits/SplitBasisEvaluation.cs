using System.Collections.Immutable;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// One exact observation on one requested date. Findings are audit data only. Re-evaluate against
/// fresh facts and the full history on every read so a revised or removed input cannot authorize a skip.
/// </summary>
public sealed record SplitBasisEvaluation(
    int Version,
    SplitBasisFact Fact,
    DateOnly? HistoryFrom,
    DateOnly AsOf,
    ImmutableArray<SplitBasisFact> Dependencies,
    ImmutableArray<SplitBasisRow> History,
    ImmutableArray<SplitBasisFinding> Findings,
    FactSplitRestatement Restatement
)
{
    public DateOnly KnownOn => Fact.FiledDate;
    public decimal? ArithmeticValue => Restatement.Unresolved ? null : Restatement.Value;
}
