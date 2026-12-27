using Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;
using Equibles.TestSupport;
using static Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements.ReleaseFourthQuarterLine;

namespace Equibles.UnitTests.Sec;

public class ReleaseFourthQuarterFiguresReaderTests
{
    private static readonly DateOnly YearEnd = new(2025, 12, 31);
    private static readonly DateOnly Filed = new(2026, 2, 18);

    private static List<(ReleaseFourthQuarterLine Line, decimal Quarter, decimal Year)> Read(
        string release,
        int fiscalYear = 2025
    ) =>
        [
            .. ReleaseFourthQuarterReader
                .ReadFigures(release, Filed, YearEnd, fiscalYear, "USD")
                .Select(figure => (figure.Line, figure.Quarter, figure.Year)),
        ];

    /// <summary>
    /// Two rows carry one label, the second on a tax-equivalent basis: both come back, since only the full year
    /// the annual report files tells them apart. Income for the common shareholders is not net income.
    /// </summary>
    [Fact]
    public void ReadFigures_ColumnsNamedByQuarter_ReturnsEveryCandidateRow()
    {
        Read(
                YearEndFigureReleases.BankOfAmerica
                    + "\n\n"
                    + YearEndFigureReleases.BankOfAmericaTaxEquivalent
            )
            .Should()
            .Equal(
                (Revenue, 28_367m, 113_097m),
                (NetIncome, 7_647m, 30_509m),
                (Revenue, 28_532m, 113_706m)
            );
    }

    /// <summary>"Total" stands under "Net sales" twice: the second adds other income, and is named the same.</summary>
    [Fact]
    public void ReadFigures_QuarterAndYearUnderAYearOfTheirOwn_ReadsThatYear()
    {
        var figures = ReleaseFourthQuarterReader.ReadFigures(
            YearEndFigureReleases.Occidental,
            Filed,
            YearEnd,
            2025
        );

        figures
            .Select(figure => (figure.Label, figure.Quarter, figure.Year))
            .Should()
            .Equal(
                ("Net sales: Total", 5_112m, 21_593m),
                ("Net sales: Total", 5_423m, 22_075m),
                ("NET INCOME (LOSS)", 114m, 2_369m)
            );
        figures[0].SourceLine.Should().Be(9);
    }

    [Fact]
    public void ReadFigures_DatedColumns_ReadsTheLinesTheIncomeStatementNames()
    {
        Read(YearEndFigureReleases.GlobalPayments)
            .Should()
            .Equal(
                (Revenue, 1_896_765m, 7_705_878m),
                (NetIncome, 236_582m, 1_456_047m),
                (NetIncome, 217_524m, 1_400_107m)
            );
        Read(YearEndFigureReleases.SunCommunities)
            .Should()
            .Equal((Revenue, 515.2m, 2_306.1m), (NetIncome, 130.6m, 1_430.2m));
        Read(YearEndFigureReleases.Mechanics).Should().Equal((NetIncome, 124_302m, 265_739m));
    }

    private static string Table(string quarter, string before, string year, string title = "") =>
        $"""
            | {title} | {quarter} | {before} | {year} |
            | --- | --- | --- | --- |
            | Net sales | 100 | 90 | 400 |
            | Cost of sales | 60 | 50 | 240 |
            | Net earnings | 10 | 9 | 40 |
            """;

    [Theory]
    [InlineData("Fourth Quarter 2025", "Third Quarter 2025", "Full Year 2025")]
    [InlineData("4th Quarter 2025", "3rd Quarter 2025", "Total Year 2025")]
    [InlineData("4Q25", "3Q25", "FY25")]
    [InlineData("4Q 2025", "3Q 2025", "Year 2025")]
    [InlineData("Q4 2025", "Q3 2025", "Fiscal Year 2025")]
    [InlineData("Q4'25", "Q3'25", "FY'25")]
    [InlineData("Q4 FY25", "Q3 FY25", "FY 2025")]
    [InlineData("Qtr 4 2025", "Qtr 3 2025", "TY 2025")]
    [InlineData("Fourth Quarter 2025 (unaudited)", "Q4 2024", "Twelve Months 2025 (1)")]
    [InlineData("Q4 2025", "Q4 2024", "Year Ended December 31, 2025")]
    public void ReadFigures_QuarterNamedInOtherWords_ReadsIt(
        string quarter,
        string before,
        string year
    )
    {
        Read(Table(quarter, before, year))
            .Should()
            .Equal((Revenue, 100m, 400m), (NetIncome, 10m, 40m));
    }

    /// <summary>A company names its year for the calendar year it starts or ends in.</summary>
    [Fact]
    public void ReadFigures_YearInTheCompanysOwnNaming_ReadsThatYearAlone()
    {
        var release = Table("Q4 2024", "Q4 2023", "Fiscal Year 2024");

        Read(release, fiscalYear: 2024).Should().HaveCount(2);
        Read(release).Should().BeEmpty();
    }

    [Fact]
    public void ReadFigures_YearOnlyOverTheTable_ReadsItWhereTheTableNamesOneYear()
    {
        Read(Table("Fourth Quarter", "Third Quarter", "Full Year", "Fiscal 2025"))
            .Should()
            .HaveCount(2);
        Read(Table("Fourth Quarter", "Third Quarter", "Full Year", "2025 and 2024"))
            .Should()
            .BeEmpty();
        Read(Table("Fourth Quarter", "Third Quarter", "Full Year")).Should().BeEmpty();
    }

    // Each heading leaves the period, its year or its basis open, or names another one.
    [Theory]
    [InlineData("Q4 2024", "Q3 2025", "FY 2025")]
    [InlineData("Q4 2025", "Q3 2025", "FY 2024")]
    [InlineData("Q4", "Q3", "FY 2025")]
    [InlineData("Q4 2025", "Q3 2025", "Full Year")]
    [InlineData("Q4 2025 Adjusted", "Q3 2025", "FY 2025")]
    [InlineData("Q4 2025 (non-GAAP)", "Q3 2025", "FY 2025")]
    [InlineData("Q4 2025 vs. Q4 2024", "Q3 2025", "FY 2025")]
    [InlineData("Q4 2025", "Q3 2025", "Year to Date 2025")]
    [InlineData("Q4 2025", "Q3 2025", "Prior Year 2025")]
    [InlineData("Q4 2025", "Q3 2025", "Pro Forma Full Year 2025")]
    [InlineData("Consumer Q4 2025", "Q3 2025", "FY 2025")]
    [InlineData("Q4 2025", "Fourth Quarter 2025", "FY 2025")]
    public void ReadFigures_HeadingThatIsNotThePeriodAlone_ReadsNone(
        string quarter,
        string before,
        string year
    )
    {
        Read(Table(quarter, before, year)).Should().BeEmpty();
    }

    /// <summary>A year row's last cell belongs to the group it stands under, not to the quarters beside it.</summary>
    [Fact]
    public void ReadFigures_YearsUnderAnotherHeading_DoNotNameTheQuarter()
    {
        var release = YearEndFigureReleases.BankOfAmerica.Replace(
            "Fourth Quarter 2025",
            "Fourth Quarter"
        );

        Read(release).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Net income (loss)", true)]
    [InlineData("Net (loss) income", true)]
    [InlineData("Net loss and comprehensive loss", true)]
    [InlineData("Net income including noncontrolling interests", true)]
    [InlineData("Net income attributable to shareholders of the Company", true)]
    [InlineData("Net income attributable to common stockholders", false)]
    [InlineData("Net income applicable to common shareholders", false)]
    [InlineData("Net income attributable to noncontrolling interests", false)]
    [InlineData("Net income from continuing operations", false)]
    [InlineData("Net income per share", false)]
    [InlineData("Adjusted net income", false)]
    [InlineData("Net income (non-GAAP)", false)]
    [InlineData("Net income (FTE)", false)]
    [InlineData("Net interest income", false)]
    public void ReadFigures_RowOfProfit_IsReadOnlyWhereItIsNetIncome(string label, bool isRead)
    {
        var release = Table("Q4 2025", "Q3 2025", "FY 2025").Replace("Net earnings", label);

        Read(release).Should().HaveCount(isRead ? 2 : 1);
    }

    [Theory]
    [InlineData("| Tax-equivalent basis: | | | |")]
    [InlineData("| Non-GAAP measures: | | | |")]
    [InlineData("| Per share: | | | |")]
    public void ReadFigures_NetIncomeUnderAHeadingOfAnotherMeasure_IsNotRead(string heading)
    {
        var release = Table("Q4 2025", "Q3 2025", "FY 2025")
            .Replace("| Net earnings", heading + "\n| Net earnings");

        Read(release).Should().Equal((Revenue, 100m, 400m));
    }

    [Fact]
    public void ReadFigures_TableTitledAsAdjusted_ReadsNone()
    {
        Read(Table("Q4 2025", "Q3 2025", "FY 2025", "Adjusted results")).Should().BeEmpty();
    }

    [Fact]
    public void ReadFigures_ReleaseOfAnotherYearOrTableInAnotherCurrency_ReadsNone()
    {
        var release = Table("Q4 2025", "Q3 2025", "FY 2025");

        ReleaseFourthQuarterReader
            .ReadFigures(release, new(2026, 5, 20), YearEnd, 2025)
            .Should()
            .BeEmpty();
        Read("(in millions of euros)\n\n" + release).Should().BeEmpty();
    }
}
