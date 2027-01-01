namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;

/// <summary>The lines <see cref="ReleaseFourthQuarterReader.ReadFigures"/> reads.</summary>
public enum ReleaseFourthQuarterLine
{
    Revenue,
    NetIncome,
}

/// <summary>
/// One release row that states a line for the fourth quarter and for the full year. Both amounts are as
/// printed, at the release's own scale. A release can print a line at several figures, so a row is a
/// candidate until its full year is found equal to the annual report's.
/// </summary>
/// <param name="QuarterRounding">How far the printed quarter can stand from the exact one.</param>
/// <param name="YearRounding">The same for the year.</param>
/// <param name="Label">The row's own words, after the heading it stands under when it says only "Total".</param>
/// <param name="SourceLine">Line of the release text the row stands on (1-based).</param>
/// <param name="SourceRow">The row as the release prints it.</param>
public sealed record ReleaseFourthQuarterFigure(
    ReleaseFourthQuarterLine Line,
    DateOnly PeriodEnd,
    decimal Quarter,
    decimal Year,
    decimal QuarterRounding,
    decimal YearRounding,
    string Label,
    int SourceLine,
    string SourceRow
);
