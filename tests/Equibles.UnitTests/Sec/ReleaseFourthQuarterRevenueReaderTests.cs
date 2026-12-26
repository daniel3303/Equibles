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

    // Each of these prints a part of revenue, or another measure of it, where a reader looks for the total. What
    // it would read is no whole, and could agree with a tag that covers the same part.
    [Theory]
    [InlineData(
        "| Total net sales | 90,000 | 350,000 |",
        "| Franchise fees | 10,000 | 40,000 |",
        "| Revenues | 100,000 | 390,000 |"
    )]
    [InlineData(
        "| Total interest revenue | 90,000 | 350,000 |",
        "| Net revenues | 180,000 | 700,000 |"
    )]
    [InlineData("| Total interest revenue | 90,000 | 350,000 |")]
    [InlineData(
        "| Net sales | 90,000 | 350,000 |",
        "| Membership income | 10,000 | 40,000 |",
        "| Total | 100,000 | 390,000 |"
    )]
    [InlineData("| Total net sales (excluding fuel) | 90,000 | 350,000 |")]
    [InlineData("| Net sales (constant currency) | 90,000 | 350,000 |")]
    [InlineData("| Constant currency: | | |", "| Net sales | 90,000 | 350,000 |")]
    [InlineData("| Europe segment: | | |", "| Net sales | 90,000 | 350,000 |")]
    [InlineData("| Discontinued operations: | | |", "| Net sales | 90,000 | 350,000 |")]
    [InlineData(
        "| Composition of Core Earnings: | | |",
        "| Revenues: | | |",
        "| Total revenues | 90,000 | 350,000 |"
    )]
    [InlineData(
        "| Stores | 900 | 900 |",
        "| Europe segment: | | |",
        "| Net sales | 90,000 | 350,000 |"
    )]
    [InlineData(
        "| Net interest income (fully taxable equivalent) | 60,000 | 250,000 |",
        "| Total noninterest income | 30,000 | 100,000 |"
    )]
    // A row of dashes read as zeros states nothing.
    [InlineData("| Revenues | 0 | 0 |")]
    public void ReadRevenue_TheRowMayBeAPartOrAnotherMeasure_ReadsNone(params string[] rows)
    {
        ReleaseFourthQuarterReader.ReadRevenue(Release(rows), new(2024, 2, 29)).Should().BeNull();
    }

    [Theory]
    [InlineData("| Total net sales (1)(2) | 90,000 | 350,000 |")]
    [InlineData("| Total revenues (loss) | 90,000 | 350,000 |")]
    [InlineData("| Total net sales | 90,000 | 350,000 |", "| Net sales | 80,000 | 300,000 |")]
    [InlineData(
        "| Net sales | 90,000 | 350,000 |",
        "| Costs and expenses: | | |",
        "| Total | 100,000 | 390,000 |"
    )]
    [InlineData(
        "| Net interest income (a) | 60,000 | 250,000 |",
        "| Total noninterest income (loss) | 30,000 | 100,000 |"
    )]
    public void ReadRevenue_NothingBesideTheRowIsALargerTotal_ReadsIt(params string[] rows)
    {
        ReleaseFourthQuarterReader
            .ReadRevenue(Release(rows), new(2024, 2, 29))
            .Should()
            .BeEquivalentTo(new { Quarter = 90_000m, Year = 350_000m });
    }

    /// <summary>Fidelity National Financial prints its insurer's own statement after the tables it is a part of.</summary>
    [Theory]
    [InlineData("F&G - An Operating Segment of FNF\n\nCondensed Statements of Operations", false)]
    [InlineData("Condensed Statements of Operations", true)]
    public void ReadRevenue_TheTitleNamesASegment_ReadsNone(string title, bool read)
    {
        var release = $"{title}\n\n{Release("| Total revenues | 1,694 | 3,962 |")}";

        (ReleaseFourthQuarterReader.ReadRevenue(release, new(2024, 2, 29)) != null)
            .Should()
            .Be(read);
    }

    [Fact]
    public void ReadRevenue_ASegmentsTableStandsBesideTheStatement_ReadsTheStatement()
    {
        var segment = $"Segment Results\n\n{Release("| Net sales | 40,000 | 150,000 |")}";

        ReleaseFourthQuarterReader
            .ReadRevenue(YearEndReleases.XponentialRevenue + "\n\n" + segment, new(2024, 2, 29))
            .Quarter.Should()
            .Be(90_195m);
    }

    /// <summary>Liberty Global furnishes its Belgian subsidiary's release, in euros, beside its own.</summary>
    [Theory]
    [InlineData("USD", false)]
    [InlineData("EUR", true)]
    public void ReadRevenue_AStatementInAnotherCurrency_IsNotTheCompanys(string currency, bool read)
    {
        var release = Release("| Revenue | 712.9 | 2,665.0 |")
            .Replace("| | Three Months", "| (€ in millions) | Three Months");

        (ReleaseFourthQuarterReader.ReadRevenue(release, new(2024, 2, 29), currency) != null)
            .Should()
            .Be(read);
    }

    // A company that files in one currency can print its release in another, or beside a translation into it.
    [Theory]
    [InlineData("in thousands of U.S. dollars", "EUR", false)]
    [InlineData("in thousands of U.S. dollars", "USD", true)]
    [InlineData("US$ in thousands", "CAD", false)]
    [InlineData("in thousands of Canadian dollars", "USD", false)]
    [InlineData("in thousands of Canadian dollars", "CAD", true)]
    [InlineData("in thousands of euros and U.S. dollars", "USD", false)]
    [InlineData("in millions of ¥", "JPY", true)]
    [InlineData("in millions of ¥", "CNY", true)]
    [InlineData("in millions of yen", "CNY", false)]
    [InlineData("$ in thousands", "CAD", true)]
    public void ReadRevenue_AStatementNamesItsCurrency_IsReadOnlyInTheOneFiled(
        string named,
        string filed,
        bool read
    )
    {
        var release = Release("| Revenue | 712.9 | 2,665.0 |")
            .Replace("| | Three Months", $"| ({named}) | Three Months");

        (ReleaseFourthQuarterReader.ReadRevenue(release, new(2024, 2, 29), filed) != null)
            .Should()
            .Be(read);
    }

    private static string Release(params string[] rows) =>
        $"""
            | | Three Months Ended December 31, 2023 | Year Ended December 31, 2023 |
            | --- | --- | --- |
            {string.Join('\n', rows)}
            | Net income | 5,000 | 20,000 |
            | Total assets | 400,000 | 400,000 |
            """;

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
