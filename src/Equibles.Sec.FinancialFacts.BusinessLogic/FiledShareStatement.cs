namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// One share count a filing states: the date it counts, the date the filing was made, and the count
/// as filed.
/// </summary>
public sealed record FiledShareStatement(
    string AccessionNumber,
    DateOnly AsOf,
    DateOnly FiledDate,
    decimal Shares
);
