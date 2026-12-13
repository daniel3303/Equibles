namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The one non-current debt line a filing's balance sheet presents on a date
/// (<see cref="PresentedLine.NoncurrentDebtConcept"/>), as a debt alias's figure of that filing, date and unit is judged
/// against it.
/// </summary>
/// <param name="Tag">The us-gaap tag of the line.</param>
/// <param name="Value">The figure the line shows for the date, in the judged figure's unit.</param>
/// <param name="IncludesFinanceLeases">Whether the line is the one combined with finance lease obligations.</param>
/// <param name="Precision">
/// The statement's rounding: the smallest amount it prints (<see cref="PresentedLine.PrintedUnit"/>).
/// </param>
public sealed record PresentedDebtLine(
    string Tag,
    decimal Value,
    bool IncludesFinanceLeases,
    decimal Precision
);
