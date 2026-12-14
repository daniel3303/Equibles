namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A judged figure, the rule that judged it and every figure it was judged against, enough to repeat the judgement
/// once the figure itself is gone.
/// </summary>
public sealed record BalanceSheetVerdict(
    BalanceSheetFigure Figure,
    BalanceSheetRule Rule,
    IReadOnlyList<BalanceSheetFigure> Evidence
);
