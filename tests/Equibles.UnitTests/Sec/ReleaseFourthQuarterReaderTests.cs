using Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

public class ReleaseFourthQuarterReaderTests
{
    public static TheoryData<string, string, string, decimal, decimal, decimal, decimal> Stated =>
        new()
        {
            { YearEndReleases.Caris, "2026-02-26", "2025-12-31", 0.29m, 0.28m, -3.22m, 81_957m },
            { YearEndReleases.Omada, "2026-03-05", "2025-12-31", 0.09m, 0.08m, -0.35m, 5_159m },
            { YearEndReleases.Herc, "2026-02-17", "2025-12-31", 0.72m, 0.72m, 0.03m, 24m },
            {
                YearEndReleases.Lumentum,
                "2026-08-11",
                "2026-06-27",
                -84.65m,
                -84.65m,
                -92.96m,
                -7_161.7m
            },
            { YearEndReleases.SiTime, "2026-02-04", "2025-12-31", 0.35m, 0.34m, -1.72m, 9_166m },
        };

    [Theory]
    [MemberData(nameof(Stated))]
    public void Read_StatementThatFoots_ReadsTheQuarterBesideItsYear(
        string release,
        string filed,
        string end,
        decimal basic,
        decimal diluted,
        decimal yearDiluted,
        decimal income
    )
    {
        var quarter = ReleaseFourthQuarterReader.Read(release, DateOnly.Parse(filed));

        quarter
            .Should()
            .BeEquivalentTo(
                new
                {
                    PeriodEnd = DateOnly.Parse(end),
                    BasicEps = basic,
                    DilutedEps = diluted,
                    YearDilutedEps = yearDiluted,
                    Income = income,
                }
            );
    }

    [Fact]
    public void Read_QuotesTheRowAndItsLine()
    {
        var quarter = ReleaseFourthQuarterReader.Read(YearEndReleases.Herc, new(2026, 2, 17));

        quarter.SourceLine.Should().Be(10);
        quarter
            .SourceRow.Should()
            .Be("Earnings (loss) per share: Diluted $ 0.72 $ (1.62) $ 0.03 $ 7.40");
    }

    public static TheoryData<string> Unproven =>
        new()
        {
            YearEndReleases.IonQ,
            YearEndReleases.Rocket,
            YearEndReleases.AdjustedReconciliation,
            // The same statement for the holders of depositary shares and of another class.
            YearEndReleases.Caris.Replace("per share attributable", "per ADS attributable"),
            YearEndReleases.Caris
                + """

                    | Net income per share, Class B: |  |  |  |  |  |  |  |  |
                    | Basic | $ | 0.03 | $ | \(0.17\) | $ | \(0.32\) | $ | \(1.07\) |
                    """,
            // Only the continuing operations' figure is stated.
            YearEndReleases.Caris.Replace(
                @"Net income \(loss\) per share attributable",
                "Income from continuing operations per share attributable"
            ),
            // Dilution cannot improve the figure.
            YearEndReleases.Caris.Replace("| Diluted | $ | 0.28", "| Diluted | $ | 0.31"),
            // The six months give the same income where the third quarter earned nothing.
            YearEndReleases.Caris.Replace("Three Months Ended", "Two Quarters Ended"),
            YearEndReleases.Caris.Replace("Three Months Ended", "First Three Quarters Ended"),
            YearEndReleases.Caris.Replace("Three Months Ended", "Six Months Ended"),
            YearEndReleases.Caris.Replace("Three Months Ended", "Fourth Quarter To Date"),
            // Plural over one date: how many quarters is not said.
            YearEndReleases
                .Caris.Replace("Three Months Ended", "Quarters Ended")
                .Replace("2025 |  | 2024 |  | 2025", "2025 |  |  |  | 2025"),
            // The whole statement, or the section the rows stand in, is adjusted.
            YearEndReleases.Caris.Replace("Three Months Ended", "Non GAAP Three Months Ended"),
            YearEndReleases.Caris.Replace(
                @"| Net income \(loss\) per share",
                "| Non GAAP measures: |  |  |  |  |  |  |  |  |\n| Net income \\(loss\\) per share"
            ),
        };

    [Theory]
    [MemberData(nameof(Unproven))]
    public void Read_FigureTheStatementDoesNotProve_ReadsNone(string release)
    {
        ReleaseFourthQuarterReader.Read(release, new(2026, 3, 5)).Should().BeNull();
    }

    /// <summary>"Quarters Ended" over two dated columns states one quarter in each.</summary>
    [Fact]
    public void Read_PluralHeaderOverOneQuarterAColumn_ReadsTheQuarter()
    {
        var release = YearEndReleases.Caris.Replace("Three Months Ended", "Quarters Ended");

        ReleaseFourthQuarterReader.Read(release, new(2026, 2, 26)).DilutedEps.Should().Be(0.28m);
    }

    [Theory]
    [InlineData("Basic (undiluted)")]
    [InlineData("Undiluted")]
    [InlineData("Un-diluted")]
    [InlineData("Non-diluted")]
    [InlineData("Non GAAP diluted EPS")]
    [InlineData("Non-GAAP diluted")]
    [InlineData("Diluted, pro forma")]
    public void Read_RowThatIsNoGaapDilutedFigure_StatesNoDilutedOne(string label)
    {
        var release = YearEndReleases.Caris.Replace(
            "| Diluted | $ | 0.28",
            $"| {label} | $ | 0.29"
        );

        ReleaseFourthQuarterReader.Read(release, new(2026, 2, 26))?.DilutedEps.Should().BeNull();
    }

    [Theory]
    [InlineData("Fully diluted")]
    [InlineData("Assuming dilution")]
    public void Read_DilutedRowInOtherWords_ReadsIt(string label)
    {
        var release = YearEndReleases.Caris.Replace(
            "| Diluted | $ | 0.28",
            $"| {label} | $ | 0.28"
        );

        ReleaseFourthQuarterReader.Read(release, new(2026, 2, 26)).DilutedEps.Should().Be(0.28m);
    }

    [Fact]
    public void Read_TwoStatementsThatDiffer_ReadsNone()
    {
        var both = YearEndReleases.Caris + "\n\nParent company\n\n" + YearEndReleases.Herc;

        ReleaseFourthQuarterReader.Read(both, new(2026, 3, 5)).Should().BeNull();
    }

    [Fact]
    public void Read_ReleaseOfALaterQuarter_ReadsNone()
    {
        ReleaseFourthQuarterReader.Read(YearEndReleases.Caris, new(2026, 5, 12)).Should().BeNull();
    }
}
