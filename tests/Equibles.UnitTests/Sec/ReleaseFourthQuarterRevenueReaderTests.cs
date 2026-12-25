using Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;
using Equibles.TestSupport;

namespace Equibles.UnitTests.Sec;

public class ReleaseFourthQuarterRevenueReaderTests
{
    public static TheoryData<string, string, string, decimal, decimal, decimal> Stated =>
        new()
        {
            // The total, not one of the kinds of revenue above it.
            {
                YearEndReleases.XponentialRevenue,
                "2024-02-29",
                "2023-12-31",
                90_195m,
                318_660m,
                0.5m
            },
            // A bank without a total: net interest income and total noninterest income, not a part of either.
            {
                YearEndReleases.PeoplesRevenue,
                "2021-01-26",
                "2020-12-31",
                34_308m + 16_501m,
                138_923m + 63_672m,
                1m
            },
        };

    [Theory]
    [MemberData(nameof(Stated))]
    public void ReadRevenue_ReadsTheTotalOfTheQuarterAndTheYear(
        string release,
        string filed,
        string end,
        decimal quarter,
        decimal year,
        decimal rounding
    )
    {
        ReleaseFourthQuarterReader
            .ReadRevenue(release, DateOnly.Parse(filed))
            .Should()
            .BeEquivalentTo(
                new
                {
                    PeriodEnd = DateOnly.Parse(end),
                    Quarter = quarter,
                    Year = year,
                    QuarterRounding = rounding,
                    YearRounding = rounding,
                }
            );
    }

    public static TheoryData<string> Unread =>
        new()
        {
            // Two totals that differ.
            YearEndReleases.XponentialRevenue.Replace(
                "| Costs of product revenue |",
                "| Total net sales | | 80,195 | | | 61,269 | | | 308,660 | | | 234,954 | |\n| Costs of product revenue |"
            ),
            // The same statement a second time, at another figure.
            YearEndReleases.XponentialRevenue
                + "\n\n"
                + YearEndReleases.XponentialRevenue.Replace("90,195", "90,295"),
            // Only kinds of revenue, and an adjusted total.
            YearEndReleases.XponentialRevenue.Replace(
                "| Total revenue, net |",
                "| Segment revenue |"
            ),
            YearEndReleases.XponentialRevenue.Replace(
                "| Total revenue, net |",
                "| Adjusted total revenue |"
            ),
            YearEndReleases.XponentialRevenue.Replace(
                "| Total revenue, net |",
                "| % of revenues |"
            ),
            // No line of net income: a table of segments or of highlights, not the income statement.
            YearEndReleases.XponentialRevenue.Replace(@"| Net income \(loss\) |", "| Studios |"),
            // A bank that states one half of its top line.
            YearEndReleases.PeoplesRevenue.Replace(
                "| Net interest income |",
                "| Interest margin |"
            ),
            YearEndReleases.PeoplesRevenue.Replace(
                "| Total non-interest income |",
                "| Fee-based income |"
            ),
            "The company announced a quarterly dividend.",
        };

    [Theory]
    [MemberData(nameof(Unread))]
    public void ReadRevenue_NoSingleTotal_ReadsNone(string release)
    {
        ReleaseFourthQuarterReader.ReadRevenue(release, new(2024, 2, 29)).Should().BeNull();
    }

    [Theory]
    [InlineData("Net sales")]
    [InlineData("Revenues")]
    [InlineData("Total net revenue (1)")]
    [InlineData("Net sales and operating revenues")]
    [InlineData("Total revenues, net of interest expense")]
    public void ReadRevenue_TheTotalInOtherWords_ReadsIt(string label)
    {
        var release = YearEndReleases.XponentialRevenue.Replace("Total revenue, net", label);

        ReleaseFourthQuarterReader
            .ReadRevenue(release, new(2024, 2, 29))
            .Quarter.Should()
            .Be(90_195m);
    }

    /// <summary>Highlights in millions beside the statement in thousands state one revenue.</summary>
    [Fact]
    public void ReadRevenue_TheSameTotalAtTwoScales_ReadsTheFinerOne()
    {
        const string highlights = """

            | | Three Months Ended December 31, | | Year Ended December 31, | |
            | --- | --- | --- | --- | --- |
            | \(in millions\) | 2023 | 2022 | 2023 | 2022 |
            | Revenue | 90.2 | 71.3 | 318.7 | 245.0 |
            | Net income \(loss\) | \(9.1\) | \(0.4\) | \(1.7\) | 2.9 |
            """;

        ReleaseFourthQuarterReader
            .ReadRevenue(YearEndReleases.XponentialRevenue + "\n" + highlights, new(2024, 2, 29))
            .Quarter.Should()
            .Be(90_195m);
        ReleaseFourthQuarterReader
            .ReadRevenue(
                YearEndReleases.XponentialRevenue + "\n" + highlights.Replace("90.2", "89.9"),
                new(2024, 2, 29)
            )
            .Should()
            .BeNull();
    }
}
