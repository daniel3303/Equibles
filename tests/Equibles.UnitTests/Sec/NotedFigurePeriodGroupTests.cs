using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Mcp.Tools;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Filings that date one flow period a day or more apart: where the host proves it with a key
/// (<see cref="NotedFigure.PeriodGroup"/>), the filing decides which figure is shown and not the later end. Every
/// figure keeps the dates its filing gives it, and without a sound key nothing is joined.
/// </summary>
public sealed class NotedFigurePeriodGroupTests : NotedFigureTestBase
{
    private const string Key = "year-2024";

    // 100 is the first filing's and 99 the later one's, whichever of them ends the year a day early.
    [Theory]
    [InlineData("2024-12-31", "2024-12-30")]
    [InlineData("2024-12-30", "2024-12-31")]
    public async Task NearEnds_TheFilingDecidesInEveryReading(string firstEnd, string laterEnd)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(First(firstEnd), Later(laterEnd));

        var statement = await Statement(noted);
        statement.Text.Should().Contain(StatementRow("$99,000,000", laterEnd));
        statement.Text.Should().NotContain("$100,000,000");
        var line = statement.Capture.Lines.Single(l => l.Fact.Noted != null);
        (line.Fact.Value, line.Fact.PeriodEnd)
            .Should()
            .Be((99_000_000m, DateOnly.Parse(laterEnd)));
        statement
            .Capture.Lines.Where(l => l != line)
            .Should()
            .Equal((await Statement(null)).Capture.Lines);

        // Until the later filing is known, nothing ties a figure of the 30th to a statement of the 31st.
        var before = await Statement(noted, asOf: "2025-02-28");
        before.Text.Contains("$100,000,000").Should().Be(firstEnd == "2024-12-31");
        before.Text.Should().NotContain("$99,000,000");

        var latest = await History(noted);
        latest.Text.Should().Contain(HistoryRow(laterEnd, "$99,000,000"));
        var row = latest.Capture.NotedRows.Should().ContainSingle().Subject;
        (row.Value, row.PeriodEnd).Should().Be((99_000_000m, DateOnly.Parse(laterEnd)));
        var original = await History(noted, asOriginallyReported: true);
        original.Text.Should().Contain(HistoryRow(firstEnd, "$100,000,000"));
        original.Capture.NotedRows.Should().ContainSingle();

        // A change, a sum or a quarter is worked out from these.
        var without = await History(null);
        latest.Capture.Rows.Should().Equal(without.Capture.Rows);
        latest.WithoutNoted.Should().Be(without.Text);
        latest.Capture.TotalPeriods.Should().Be(without.Capture.TotalPeriods + 1);
    }

    [Fact]
    public async Task NearEnds_FiledOnOneDay_GoByAccession()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            First("2024-12-31") with
            {
                AccessionNumber = "ACME-25-000001",
            },
            Later("2024-12-30") with
            {
                FiledDate = new DateOnly(2025, 2, 14),
                AccessionNumber = "ACME-25-000002",
            }
        );

        await Shows(noted, "$99,000,000", original: "$100,000,000");
    }

    [Fact]
    public async Task NearEnds_GoByFormAndConceptBeforeTheFilingsDay()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var annual = First("2024-12-30");
        var release = Later("2024-12-31") with { Form = DocumentType.EightK };
        await Shows(new NotedHost(release, annual), "$100,000,000", original: "$100,000,000");
        // The other tag of the line includes minorities, so the preferred one comes first.
        var inclusive = Later("2024-12-31") with { Concept = Noted(Concept("ProfitLoss")).Concept };
        await Shows(new NotedHost(inclusive, annual), "$100,000,000", original: "$100,000,000");

        var both = new NotedHost(release, annual);
        (await History(both, form: "10-K"))
            .Text.Should()
            .Contain(HistoryRow("2024-12-30", "$100,000,000"));
        (await History(both, form: "8-K"))
            .Capture.NotedRows.Should()
            .ContainSingle()
            .Which.PeriodEnd.Should()
            .Be(new DateOnly(2024, 12, 31));
    }

    // The display omits the stored figure (it is stamped with another year), and it ends on only one of the days the
    // host proves to be one period. The last case is stored under the line's other tag.
    [Theory]
    [InlineData("2024-12-31", "NetIncomeLoss")]
    [InlineData("2024-12-30", "NetIncomeLoss")]
    [InlineData("2024-12-30", "ProfitLoss")]
    public async Task AFactStoredForAnyOfTheDays_ComesBeforeTheWholeGroup(string end, string tag)
    {
        var issuer = YearlyCompany();
        Fact(
            issuer,
            tag == "NetIncomeLoss" ? NetIncome : Concept(tag),
            55m,
            "2024-01-01",
            end,
            SecFiscalPeriod.FullYear,
            "2025-02-14",
            DocumentType.TenK
        ).FiscalYear = 2025;
        await Db.SaveChangesAsync();
        // The last one is a later report's column, which bears no key and the dates of one that does.
        var noted = new NotedHost(
            First("2024-12-30"),
            Later("2024-12-31") with
            {
                Form = DocumentType.EightK,
            },
            Later("2024-12-31") with
            {
                FiscalYear = 2025,
                PeriodGroup = null,
            }
        );

        (await Statement(noted)).Text.Should().Be((await Statement(null)).Text);
        (await History(noted)).Text.Should().Be((await History(null)).Text);
        foreach (var form in new[] { "8-K", "10-K" })
            (await History(noted, form: form))
                .Text.Should()
                .Be((await History(null, form: form)).Text);
    }

    [Fact]
    public async Task ADerivedQuarter_ComesBeforeTheWholeGroup()
    {
        QuarterlyCompany("ACME");
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Quarter(77m, "2024-06-30"),
            Quarter(78m, "2024-06-29") with
            {
                FiledDate = new DateOnly(2025, 3, 1),
            }
        );

        (await Statement(noted, period: "Q2"))
            .Text.Should()
            .Be((await Statement(null, period: "Q2")).Text);
        (await History(noted)).Text.Should().Be((await History(null)).Text);
    }

    // A 52-week year can end on 1 January and the next on 30 December, both in 2024.
    [Theory]
    [InlineData("year-2023")]
    [InlineData(null)]
    public async Task AnotherPeriodUnderTheSameLabel_IsNotOfTheGroup(string key)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var other = Noted(NetIncome, 44m, start: "2023-01-02", end: "2024-01-01") with
        {
            FiledDate = new DateOnly(2025, 6, 1),
            PeriodGroup = key,
        };

        await Shows(
            new NotedHost(other, First("2024-12-31"), Later("2024-12-30")),
            "$99,000,000",
            original: "$100,000,000"
        );
    }

    // Each is read as it is without a key: by the later end.
    [Theory]
    [InlineData("no key", false)]
    [InlineData("a blank key", false)]
    [InlineData("two keys", false)]
    [InlineData("ends eight days apart", true)]
    [InlineData("starts eight days apart", true)]
    [InlineData("another year under the key", true)]
    [InlineData("another label", false)]
    public async Task WithoutSoundEvidence_NothingIsJoined(string evidence, bool warns)
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var first = First("2024-12-31");
        var later = Later("2024-12-30");
        NotedFigure[] figures = evidence switch
        {
            "no key" => [first with { PeriodGroup = null }, later with { PeriodGroup = null }],
            "a blank key" => [first with { PeriodGroup = " " }, later with { PeriodGroup = "" }],
            "two keys" => [first, later with { PeriodGroup = "another" }],
            "ends eight days apart" => [first, Later("2024-12-23")],
            "starts eight days apart" =>
            [
                first,
                later with
                {
                    PeriodStart = new DateOnly(2024, 1, 9),
                },
            ],
            "another year under the key" =>
            [
                first,
                later,
                Noted(NetIncome, 44m, start: "2023-01-02", end: "2024-01-01") with
                {
                    PeriodGroup = Key,
                },
            ],
            _ => [first, later with { FiscalYear = 2025 }],
        };
        var facts = new Warnings<FinancialFactsTools>();

        var statement = await Statement(new NotedHost(figures));
        statement.Text.Should().Contain(StatementRow("$100,000,000", "2024-12-31"));
        statement
            .Text.Should()
            .Be((await Statement(new NotedHost(WithoutKeys(figures)))).Text)
            .And.NotContain("$99,000,000");
        var history = await Facts(noted: new NotedHost(figures), logger: facts)
            .GetFinancialFact("ACME", "net-income");
        history
            .ReplaceLineEndings("\n")
            .Should()
            .Contain(HistoryRow("2024-12-31", "$100,000,000"))
            .And.Be((await History(new NotedHost(WithoutKeys(figures)))).Text);
        facts.Said.Should().HaveCount(warns ? 1 : 0);
        if (warns)
            facts.Said[0].Should().ContainAll("FullYear", "2024").And.NotContain(Note);
    }

    [Fact]
    public async Task EndsSevenDaysApart_AreStillOnePeriod()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();

        await Shows(
            new NotedHost(First("2024-12-31"), Later("2024-12-24")),
            "$99,000,000",
            original: "$100,000,000"
        );
    }

    // A quarter and a year end together, and a key the host uses for both joins neither to the other.
    [Fact]
    public async Task AYearAndAQuarterUnderOneKey_StayApart()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var quarter = Noted(NetIncome, 20m, SecFiscalPeriod.Q4, "2024-10-01") with
        {
            FiledDate = new DateOnly(2025, 6, 1),
            PeriodGroup = Key,
        };

        var noted = new NotedHost(quarter, First("2024-12-31"), Later("2024-12-30"));
        (await Statement(noted)).Text.Should().Contain(StatementRow("$99,000,000", "2024-12-30"));
        (await History(noted))
            .Capture.NotedRows.Select(row => (row.Period, row.Value))
            .Should()
            .BeEquivalentTo([
                (SecFiscalPeriod.Q4, 20_000_000m),
                (SecFiscalPeriod.FullYear, 99_000_000m),
            ]);
    }

    [Fact]
    public async Task BalancesUnderOneKey_KeepTheirOwnDates()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var noted = new NotedHost(
            Noted(Liabilities, 77m, start: "2024-12-31") with
            {
                PeriodGroup = Key,
            },
            Noted(Liabilities, 78m, start: "2024-12-30", end: "2024-12-30") with
            {
                PeriodGroup = Key,
                FiledDate = new DateOnly(2025, 3, 1),
            }
        );

        (await History(noted, "total-liabilities")).Capture.NotedRows.Should().HaveCount(2);
        (await Statement(noted, "balance"))
            .Text.Should()
            .Contain("| Total Liabilities | $77,000,000 |")
            .And.NotContain("$78,000,000");
    }

    // The next report repeats the year under its own label: one row, though the group shows another of the dates.
    [Fact]
    public async Task ALaterReportsColumnOfTheYear_IsNotASecondRow()
    {
        YearlyCompany();
        await Db.SaveChangesAsync();
        var column = Noted(NetIncome, 98m) with
        {
            FiscalYear = 2025,
            FiledDate = new DateOnly(2026, 2, 13),
        };

        var history = await History(
            new NotedHost(column, First("2024-12-31"), Later("2024-12-30"))
        );

        var row = history.Capture.NotedRows.Should().ContainSingle().Subject;
        (row.FiscalYear, row.Value).Should().Be((2024, 99_000_000m));
    }

    // Only the first filing states the tax, and it ends the year a day before the statement does.
    [Fact]
    public async Task Statement_ALineOnlyTheOtherFilingStates_IsShownWithItsOwnEnd()
    {
        Issuer("ACME");
        await Db.SaveChangesAsync();
        var tax = First("2024-12-30") with
        {
            Concept = Noted(Concept("IncomeTaxExpenseBenefit")).Concept,
            Value = 9_000_000m,
        };
        var income = Later("2024-12-31");

        var statement = await Statement(new NotedHost(tax, income));

        statement
            .Text.Should()
            .Contain(StatementRow("$99,000,000", "2024-12-31"))
            .And.Contain($"| Income Tax | $9,000,000 | USD | {Basis} | 2024-01-01 | 2024-12-30 |");
        (await Statement(new NotedHost(WithoutKeys([tax, income]))))
            .Text.Should()
            .NotContain("| Income Tax |");
    }

    private NotedFigure First(string end) =>
        Noted(NetIncome, 100m, end: end) with
        {
            PeriodGroup = Key,
        };

    private NotedFigure Later(string end) =>
        Noted(NetIncome, 99m, end: end) with
        {
            FiledDate = new DateOnly(2025, 3, 1),
            AccessionNumber = "ACME-2025-03-01",
            PeriodGroup = Key,
        };

    private NotedFigure Quarter(decimal millions, string end) =>
        Noted(NetIncome, millions, SecFiscalPeriod.Q2, "2024-04-01", end) with
        {
            PeriodGroup = Key,
        };

    private static NotedFigure[] WithoutKeys(NotedFigure[] figures) =>
        [.. figures.Select(figure => figure with { PeriodGroup = null })];

    private static string StatementRow(string value, string end) =>
        $"| Net Income | {value} | USD | {Basis} | 2024-01-01 | {end} |";

    private static string HistoryRow(string end, string value) =>
        $"| 2024-01-01 | {end} | 2024 | FY | {value} {Marker} |";

    private async Task Shows(INotedFigureSource noted, string latest, string original)
    {
        (await Statement(noted)).Text.Should().Contain($"| Net Income | {latest} | USD | {Basis} |");
        foreach (var (reading, value) in new[] { (false, latest), (true, original) })
        {
            var history = await History(noted, asOriginallyReported: reading);
            history.Capture.NotedRows.Should().ContainSingle();
            history.Text.Should().Contain($"| {value} {Marker} |");
        }
    }
}
