using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A year first filed at 100.437M less quarters of 70.017M: a fourth quarter of 30.420M, against what the
/// company's release prints.
/// </summary>
public class FirstFiledReleaseChecksTests
{
    private static readonly Guid Revenues = Guid.NewGuid();
    private static readonly DateOnly YearEnd = new(2023, 12, 31);

    [Theory]
    [InlineData("30420", "100437", FirstFiledReleaseOutcome.Agrees)]
    [InlineData("30420000", "100437000", FirstFiledReleaseOutcome.Agrees)]
    [InlineData("30.4", "100.4", FirstFiledReleaseOutcome.Agrees)]
    [InlineData("30", "100", FirstFiledReleaseOutcome.Agrees)]
    // Rounded one by one, the four quarters can miss the year by a unit.
    [InlineData("30421", "100437", FirstFiledReleaseOutcome.Agrees)]
    [InlineData("30500", "100437", FirstFiledReleaseOutcome.Disagrees)]
    [InlineData("30420", "100500", FirstFiledReleaseOutcome.Disagrees)]
    // The filed tag covers a part of the total the release prints.
    [InlineData("90200", "318700", FirstFiledReleaseOutcome.Disagrees)]
    // Each figure fits a scale, but not the same one.
    [InlineData("30420", "100.4", FirstFiledReleaseOutcome.Disagrees)]
    public void Of_AReleaseThatStatesBothFigures_ComparesThemAsPrinted(
        string quarter,
        string year,
        FirstFiledReleaseOutcome expected
    )
    {
        var checks = new FirstFiledReleaseChecks([Stated(quarter, year)], showsUnchecked: true);

        checks.Of(Judged()).Should().Be(expected);
        checks.Shows(Judged()).Should().Be(expected == FirstFiledReleaseOutcome.Agrees);
    }

    // Zeros and coarsely printed figures fit almost any filed one, so they neither confirm nor refuse it.
    [Theory]
    [InlineData("0", "0", 30_000_000, 100_000_000)]
    [InlineData("0", "0", 0, 0)]
    [InlineData("0", "100", 300_000, 100_000_000)]
    [InlineData("1", "4", 1_300_000_000, 4_200_000_000)]
    [InlineData("10", "41", 12_000_000, 42_000_000)]
    [InlineData("3", "100", 3_400_000, 100_000_000)]
    [InlineData("30", "9", 30_000_000, 9_000_000)]
    public void Of_ARowPrintedTooCoarselyForItsSize_IsUnchecked(
        string quarter,
        string year,
        long filedQuarter,
        long filedYear
    )
    {
        var judged = new FirstFiledYear<FiledFactVersion>(
            FirstFiledOutcome.AsFirstFiled,
            Version("2023-01-01", "2023-12-31", filedYear),
            [Version("2023-01-01", "2023-09-30", filedYear - filedQuarter)]
        );
        var stated = Stated(quarter, year);

        new FirstFiledReleaseChecks([stated])
            .Of(judged)
            .Should()
            .Be(FirstFiledReleaseOutcome.Unchecked);
        new FirstFiledReleaseChecks([stated]).Contradicts(Quarter(filedQuarter)).Should().BeFalse();
    }

    // However the reader came to the quarter. The release's figures stand in thousands beside any filed scale.
    [Theory]
    [InlineData("30420", "100437", 30_420_000, false)]
    [InlineData("30420", "100437", 30_500_000, true)]
    [InlineData("50809", "202595", 128_000, true)]
    [InlineData("50.8", "202.6", 50_809_000, false)]
    [InlineData("0", "0", 30_420_000, false)]
    [InlineData(null, null, 30_420_000, false)]
    public void Contradicts_AShownQuarter_OnlyWhereAReleaseStatesAnother(
        string quarter,
        string year,
        long shown,
        bool expected
    )
    {
        new FirstFiledReleaseChecks([Stated(quarter, year)])
            .Contradicts(Quarter(shown))
            .Should()
            .Be(expected);
        FirstFiledReleaseChecks.NoStore.Contradicts(Quarter(shown)).Should().BeFalse();
    }

    // Today's year is not the one the release states; the quarter still is.
    [Fact]
    public void Contradicts_ARestatedYearWithTheSameQuarter_No()
    {
        var quarter = new FinancialFact
        {
            FiscalPeriod = SecFiscalPeriod.Q4,
            PeriodStart = new(2023, 10, 1),
            PeriodEnd = YearEnd,
            Value = 30_420_000m,
            WorkedOutFrom =
            [
                Version("2023-01-01", "2023-12-31", 99_000_000m).Fact,
                Version("2023-01-01", "2023-09-30", 68_580_000m).Fact,
            ],
        };

        new FirstFiledReleaseChecks([Stated("30420", "100437")])
            .Contradicts(quarter)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shows_NoReleaseStatesTheQuarter_FollowsTheHost(bool showsUnchecked)
    {
        var checks = new FirstFiledReleaseChecks(
            [Stated(null, null)],
            showsUnchecked: showsUnchecked
        );

        checks.Of(Judged()).Should().Be(FirstFiledReleaseOutcome.Unchecked);
        checks.Shows(Judged()).Should().Be(showsUnchecked);
    }

    [Fact]
    public void Of_NoStoreOrAYearNotLookedUp_AreToldApartAndNeverShown()
    {
        var other = Stated("30420", "100437");
        other.PeriodEnd = YearEnd.AddYears(-1);
        var notReached = new FirstFiledReleaseChecks([other], showsUnchecked: true);

        notReached.Of(Judged()).Should().Be(FirstFiledReleaseOutcome.NotLookedUp);
        notReached.Shows(Judged()).Should().BeFalse();
        FirstFiledReleaseChecks
            .NoStore.Of(Judged())
            .Should()
            .Be(FirstFiledReleaseOutcome.NoReleaseStore);
        FirstFiledReleaseChecks.NoStore.Shows(Judged()).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, null, 30_420_000, true)]
    [InlineData(null, null, 30_419_000, false)]
    [InlineData("30420", "100437", 30_419_000, true)]
    [InlineData("90200", "318700", 30_420_000, false)]
    public void Shows_TheReaderShowsTheSameFigureAnyway_OnlyAContradictionTakesItAway(
        string quarter,
        string year,
        int shownAnyway,
        bool expected
    )
    {
        var row = Version("2023-10-01", "2023-12-31", shownAnyway).Fact;
        row.FiscalPeriod = SecFiscalPeriod.Q4;

        new FirstFiledReleaseChecks([Stated(quarter, year)])
            .Beside([row])
            .Shows(Judged())
            .Should()
            .Be(expected);
        FirstFiledReleaseChecks
            .NoStore.Beside([row])
            .Shows(Judged())
            .Should()
            .Be(shownAnyway == 30_420_000);
    }

    // The matcher finds such a figure by the tag's own values: it can refuse the quarter and never confirm it.
    [Theory]
    [InlineData("2023-10-01", 30_420_000, FirstFiledReleaseOutcome.Unchecked)]
    [InlineData("2023-10-01", 31_000_000, FirstFiledReleaseOutcome.Disagrees)]
    [InlineData("2023-01-01", 100_437_000, FirstFiledReleaseOutcome.Unchecked)]
    [InlineData("2023-01-01", 101_000_000, FirstFiledReleaseOutcome.Disagrees)]
    public void Of_AFigurePlacedByTheTagsOwnValues_OnlyRefuses(
        string start,
        int value,
        FirstFiledReleaseOutcome expected
    )
    {
        var figure = new ReleaseStatementFigure
        {
            FinancialConceptId = Revenues,
            Unit = "USD",
            PeriodStart = DateOnly.Parse(start),
            PeriodEnd = YearEnd,
            Value = value,
        };

        new FirstFiledReleaseChecks([Stated(null, null)], [figure])
            .Of(Judged())
            .Should()
            .Be(expected);
    }

    private static FinancialFact Quarter(long value) =>
        Version("2023-10-01", "2023-12-31", value).Fact;

    private static ReleaseStatedRevenue Stated(string quarter, string year)
    {
        var row = new ReleaseStatedRevenue { PeriodEnd = YearEnd };
        if (quarter == null)
            return row;
        row.Quarter = decimal.Parse(quarter, System.Globalization.CultureInfo.InvariantCulture);
        row.Year = decimal.Parse(year, System.Globalization.CultureInfo.InvariantCulture);
        row.QuarterRounding = HalfUnit(row.Quarter.Value);
        row.YearRounding = HalfUnit(row.Year.Value);
        return row;
    }

    private static decimal HalfUnit(decimal printed) =>
        new(5, 0, 0, false, (byte)(printed.Scale + 1));

    private static FirstFiledYear<FiledFactVersion> Judged() =>
        new(
            FirstFiledOutcome.AsFirstFiled,
            Version("2023-01-01", "2023-12-31", 100_437_000m),
            [
                Version("2023-01-01", "2023-03-31", 20_112_000m),
                Version("2023-04-01", "2023-06-30", 25_163_000m),
                Version("2023-07-01", "2023-09-30", 24_742_000m),
            ]
        );

    private static FiledFactVersion Version(string start, string end, decimal value) =>
        new(
            new FinancialFact
            {
                FinancialConceptId = Revenues,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = DateOnly.Parse(start),
                PeriodEnd = DateOnly.Parse(end),
                Value = value,
            }
        );
}
