namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// What <see cref="BalanceSheetEvaluator"/> found in an issuer's balances: the figures refused, and the suspicions it
/// could not prove, which stay served and are only counted.
/// </summary>
public sealed record BalanceSheetJudgement(
    IReadOnlyList<BalanceSheetVerdict> Refused,
    IReadOnlyList<BalanceSheetVerdict> Suspected
);
