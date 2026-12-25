using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;

/// <summary>
/// The fourth quarter's total revenue as a year-end release states it, beside the full year of the same
/// row. Both amounts are as printed, at the release's own scale.
/// </summary>
/// <param name="QuarterRounding">How far the printed quarter can stand from the exact one.</param>
/// <param name="YearRounding">The same for the year.</param>
/// <param name="SourceLine">Line of the release text the quoted row stands on (1-based).</param>
/// <param name="SourceRow">The row as the release prints it; for a bank, its net interest income.</param>
public sealed record ReleaseFourthQuarterRevenue(
    DateOnly PeriodEnd,
    decimal Quarter,
    decimal Year,
    decimal QuarterRounding,
    decimal YearRounding,
    int SourceLine,
    string SourceRow
)
{
    /// <summary>A 52/53-week year's release can name the month's last day.</summary>
    public const int YearEndToleranceDays = 7;

    /// <summary>
    /// The one revenue all of <paramref name="readings"/> state, at its finest print; null where there is
    /// none or two of them differ. The same amount in millions in one table and in thousands in another is
    /// one revenue.
    /// </summary>
    public static ReleaseFourthQuarterRevenue Single(
        IReadOnlyCollection<ReleaseFourthQuarterRevenue> readings
    )
    {
        var finest = readings.MaxBy(reading => Math.Abs(reading.Year));
        return finest != null && readings.All(finest.IsStatedBy) ? finest : null;
    }

    private bool IsStatedBy(ReleaseFourthQuarterRevenue other) =>
        Math.Abs(other.PeriodEnd.DayNumber - PeriodEnd.DayNumber) <= YearEndToleranceDays
        && ReleaseScales.All.Any(scale =>
            Math.Abs(other.Quarter * scale - Quarter)
                <= other.QuarterRounding * scale + QuarterRounding
            && Math.Abs(other.Year * scale - Year) <= other.YearRounding * scale + YearRounding
        );
}
