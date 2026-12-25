namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>A fiscal year judged by <see cref="FirstFiledFourthQuarter"/>.</summary>
/// <param name="Outcome">The verdict.</param>
/// <param name="Year">The year as its own annual report first stated it; null unless the quarter is read as first filed.</param>
/// <param name="Subtracted">What is taken off it: the three quarters as first filed, or a cumulative figure over some of them.</param>
public sealed record FirstFiledYear<T>(
    FirstFiledOutcome Outcome,
    T Year,
    IReadOnlyList<T> Subtracted
)
    where T : class, IFiledPeriod
{
    /// <summary>The year is restated and its fourth quarter as first filed is not proven, so no figure stands.</summary>
    public bool IsWithheld =>
        Outcome
            is FirstFiledOutcome.OriginalReportNotOnRecord
                or FirstFiledOutcome.QuarterFiledAfterOriginalReport
                or FirstFiledOutcome.OriginalReportRecastsPriorYear
                or FirstFiledOutcome.QuarterRevisedBeforeOriginalReport
                or FirstFiledOutcome.ScaleBreak
                or FirstFiledOutcome.SignsDiffer;

    public bool IsAsFirstFiled => Outcome == FirstFiledOutcome.AsFirstFiled;

    /// <summary>The fourth quarter as first filed; read it only where <see cref="IsAsFirstFiled"/>.</summary>
    public decimal FourthQuarter => Year.Value - Subtracted.Sum(period => period.Value);

    /// <summary>The filing date of the newest figure the quarter comes from.</summary>
    public DateOnly FiledDate => Subtracted.Append(Year).Max(period => period.FiledDate);
}
