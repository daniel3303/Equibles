using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// The two readers over a company whose 2024 report restates fiscal 2023 from 100M to 90M, revenue and
/// cost alike, and leaves its quarters of 20M, 25M and 25M as filed.
/// </summary>
public sealed class AsFirstFiledRevenueReadersTests : IDisposable
{
    private const string Marked = "$30,000,000 (derived, as first filed)";

    private readonly EquiblesFinancialDbContext _db = NewDb();
    private readonly FinancialConcept _revenue = Concept("Revenues");
    private readonly FinancialConcept _cost = Concept("CostOfRevenue");

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Series_ARestatedYear_ShowsTheQuarterFirstFiledOnlyWhenOptedIn()
    {
        await SeedRestatedYear();
        // Its report states 2024's fourth quarter, for 2024 recasts the year before and so has no remainder.
        Fact(
            await _db.Set<EquityIssuer>().SingleAsync(),
            _revenue,
            40m,
            "2024-10-01",
            "2024-12-31",
            SecFiscalPeriod.Q4,
            "2025-02-14",
            DocumentType.TenK
        );
        await _db.SaveChangesAsync();

        var today = await Facts(optedIn: false).GetFinancialFact("MOVE", "revenue");
        using var captured = McpResultCapture.Begin();
        var asked = await Facts(optedIn: true).GetFinancialFact("MOVE", "revenue");

        today.Should().NotContain("as first filed").And.NotContain("| 2023 | Q4 |");
        asked.Should().Contain($"| 2023-10-01 | 2023-12-31 | 2023 | Q4 | {Marked} | USD |");
        asked.Should().Contain("| 2023-01-01 | 2023-12-31 | 2023 | FY | $90,000,000 |");
        asked.Should().Contain("need not add up to a restated year");
        // The report stating 2024's quarter puts 2023 at 90M, not at the 100M its quarter comes from.
        captured
            .Get<FinancialFactHistoryCapture>()
            .Rows.Where(row => row.Period == SecFiscalPeriod.Q4)
            .Select(row => (row.FiscalYear, row.AsFirstFiled, row.YearChangeRefusal))
            .Should()
            .Equal(
                (2024, false, ChangeRefusal.FourthQuarterAsFirstFiled),
                (2023, true, (ChangeRefusal?)null)
            );
    }

    // Filed figures only, and every other line, read as they did.
    [Theory]
    [InlineData("revenue", true, null)]
    [InlineData("revenue", false, "10-K")]
    [InlineData("cost-of-revenue", false, null)]
    public async Task Series_AnotherReadingOrLine_IsTheSameEitherWay(
        string concept,
        bool original,
        string form
    )
    {
        await SeedRestatedYear();

        var asked = await Facts(optedIn: true)
            .GetFinancialFact("MOVE", concept, form: form, asOriginallyReported: original);

        asked.Should().Contain("| 2023-01-01 | 2023-12-31 | 2023 | FY |");
        asked
            .Should()
            .Be(
                await Facts(optedIn: false)
                    .GetFinancialFact("MOVE", concept, form: form, asOriginallyReported: original)
            );
    }

    // A company with half-years only: a second half is the shown year less the first, and a
    // restated year still has none.
    [Fact]
    public async Task Series_AHalfYearlyCompany_KeepsItsSecondHalf()
    {
        var issuer = Issuer("HALF");
        foreach (var (year, filed) in new[] { (2023, 2023), (2023, 2024), (2024, 2024) })
        {
            Fact(
                issuer,
                _revenue,
                45m,
                $"{year}-01-01",
                $"{year}-06-30",
                SecFiscalPeriod.Q2,
                $"{filed}-08-10",
                DocumentType.SixK
            );
        }
        Year(issuer, _revenue, 100m, 2023, "2024-03-20", DocumentType.TwentyF);
        Year(issuer, _revenue, 90m, 2023, "2025-03-20", DocumentType.TwentyF);
        Year(issuer, _revenue, 110m, 2024, "2025-03-20", DocumentType.TwentyF);
        await _db.SaveChangesAsync();

        var asked = await Facts(optedIn: true).GetFinancialFact("HALF", "revenue");

        asked.Should().Contain("| 2024 | H2 | $65,000,000 (derived) |");
        asked.Should().NotContain("| 2023 | H2 |");
        asked.Should().Be(await Facts(optedIn: false).GetFinancialFact("HALF", "revenue"));
    }

    [Fact]
    public async Task Statement_ARestatedYear_SaysTheBasisOfTheRevenueLineAlone()
    {
        await SeedRestatedYear();

        var today = await Statements(optedIn: false)
            .GetFinancialStatement("MOVE", "income", 2023, "Q4");
        using var captured = McpResultCapture.Begin();
        var asked = await Statements(optedIn: true)
            .GetFinancialStatement("MOVE", "income", 2023, "Q4");

        today.Should().NotContain("$30,000,000");
        asked.Should().Contain("$30,000,000").And.Contain("Derived quarter (as first filed)");
        asked.Should().Contain("need not add up to the restated year");
        captured
            .Get<FinancialStatementCapture>()
            .Lines.Should()
            .ContainSingle()
            .Which.Basis.Should()
            .Be("Derived quarter (as first filed)");
    }

    // The next year's figure alone, under the next stamp, shows the only report to be a later one's.
    [Fact]
    public async Task Statement_TheYearsOwnReportIsNotOnRecord_WithholdsTheLine()
    {
        var issuer = Issuer("LATE");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 100m, 2023, "2025-02-14");
        Year(issuer, _revenue, 110m, 2024, "2025-02-14");
        Year(issuer, _revenue, 90m, 2023, "2026-02-14");
        await _db.SaveChangesAsync();

        (await Statements(optedIn: true).GetFinancialStatement("LATE", "income", 2023, "Q4"))
            .Should()
            .NotContain("as first filed");
    }

    // The total's own report is not on record, so its quarter is withheld. A tag stating the year at another
    // figure is a part of it and must not take the line; one stating the same year may.
    [Theory]
    [InlineData(40, 5, null)]
    [InlineData(90, 20, 20d)]
    [InlineData(90.1, 20.1, 20.1)]
    public async Task Statement_TheTotalIsWithheld_OnlyATagOfTheSameYearStandsIn(
        double otherYear,
        double today,
        double? shown
    )
    {
        var issuer = Issuer("PART");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 100m, 2023, "2025-02-14");
        Year(issuer, _revenue, 110m, 2024, "2025-02-14");
        Year(issuer, _revenue, 90m, 2023, "2026-02-14");
        Year(issuer, _revenue, 90m, 2023, "2027-02-14");
        var other = Concept("RealEstateRevenueNet");
        SeedQuarters(issuer, other, 2023, share: otherYear == 40 ? 0.5m : 1m);
        Year(issuer, other, (decimal)otherYear, 2023, "2026-02-14");
        await _db.SaveChangesAsync();

        (await RevenueLine("PART", optedIn: false)).Value.Should().Be((decimal)today * 1_000_000m);
        (await RevenueLine("PART", optedIn: true))?.Value.Should().Be((decimal?)shown * 1_000_000m);
        ((await RevenueLine("PART", optedIn: true)) == null).Should().Be(shown == null);
    }

    // The year's own report states 90 under a second tag beside the 100 it corrects later.
    [Fact]
    public async Task Statement_TheReportStatesTheShownYearUnderAnotherTag_KeepsItsQuarter()
    {
        var issuer = Issuer("SLIP");
        SeedQuarters(issuer, _revenue, 2023);
        Year(issuer, _revenue, 100m, 2023, "2024-02-14");
        Year(issuer, _revenue, 90m, 2023, "2025-02-14");
        var other = Concept("RealEstateRevenueNet");
        SeedQuarters(issuer, other, 2023);
        Year(issuer, other, 90m, 2023, "2024-02-14");
        await _db.SaveChangesAsync();

        (await RevenueLine("SLIP", optedIn: true))
            .Should()
            .Match<FinancialFactCaptureRow>(row => row.Value == 20_000_000m && !row.AsFirstFiled);
    }

    // The filing states the quarter's interest and other income, whose sum is a stated quarter.
    [Fact]
    public async Task Statement_ThePartsStateTheQuarter_KeepsTheirSum()
    {
        await SeedRestatedYear();
        var issuer = await _db.Set<EquityIssuer>().SingleAsync();
        foreach (var tag in new[] { "InterestIncomeExpenseNet", "NoninterestIncome" })
        {
            Fact(
                issuer,
                Concept(tag),
                14m,
                "2023-10-01",
                "2023-12-31",
                SecFiscalPeriod.Q4,
                "2024-02-14",
                DocumentType.TenK
            );
        }
        await _db.SaveChangesAsync();

        (await RevenueLine("MOVE", optedIn: true))
            .Should()
            .Match<FinancialFactCaptureRow>(row => row.Value == 28_000_000m && !row.AsFirstFiled);
    }

    private async Task<FinancialFactCaptureRow> RevenueLine(string ticker, bool optedIn)
    {
        using var captured = McpResultCapture.Begin();
        await Statements(optedIn).GetFinancialStatement(ticker, "income", 2023, "Q4");
        return captured
            .Get<FinancialStatementCapture>()
            ?.Lines.SingleOrDefault(line => line.Concept == "revenue")
            ?.Fact;
    }

    private async Task SeedRestatedYear()
    {
        var issuer = Issuer("MOVE");
        foreach (var concept in new[] { _revenue, _cost })
        {
            foreach (var year in new[] { 2023, 2024 })
                SeedQuarters(issuer, concept, year);
            Year(issuer, concept, 100m, 2023, "2024-02-14");
            Year(issuer, concept, 90m, 2023, "2025-02-14");
            Year(issuer, concept, 110m, 2024, "2025-02-14");
        }
        await _db.SaveChangesAsync();
    }

    private void SeedQuarters(
        EquityIssuer issuer,
        FinancialConcept concept,
        int year,
        decimal share = 1m
    )
    {
        foreach (
            var (value, start, end, period, filed) in new[]
            {
                (20m, "01-01", "03-31", SecFiscalPeriod.Q1, "05-08"),
                (25m, "04-01", "06-30", SecFiscalPeriod.Q2, "08-08"),
                (25m, "07-01", "09-30", SecFiscalPeriod.Q3, "11-07"),
            }
        )
        {
            Fact(
                issuer,
                concept,
                value * share,
                $"{year}-{start}",
                $"{year}-{end}",
                period,
                $"{year}-{filed}",
                DocumentType.TenQ
            );
        }
    }

    private void Year(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        int year,
        string filed,
        DocumentType form = null
    ) =>
        Fact(
            issuer,
            concept,
            millions,
            $"{year}-01-01",
            $"{year}-12-31",
            SecFiscalPeriod.FullYear,
            filed,
            form ?? DocumentType.TenK
        );

    private void Fact(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        string start,
        string end,
        SecFiscalPeriod period,
        string filed,
        DocumentType form
    ) =>
        _db.Add(
            new FinancialFact
            {
                EquityIssuerId = issuer.Id,
                FinancialConcept = concept,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = DateOnly.Parse(start),
                PeriodEnd = DateOnly.Parse(end),
                Value = millions * 1_000_000m,
                FiscalYear = DateOnly.Parse(end).Year,
                FiscalPeriod = period,
                Form = form,
                FiledDate = DateOnly.Parse(filed),
                AccessionNumber = $"{issuer.Cik}-{filed}",
                DimensionsKey = "",
            }
        );

    private FinancialFactsTools Facts(bool optedIn) =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialFactsTools>.Instance,
            asFirstFiledRevenueOptIn: optedIn ? new AsFirstFiledRevenueQuarterOptIn() : null
        );

    private FinancialStatementTools Statements(bool optedIn) =>
        new(
            new StatementFactRepository(_db),
            new FinancialConceptRepository(_db),
            new EquityIssuerRepository(_db),
            new StockSplitRepository(_db),
            null,
            NullLogger<FinancialStatementTools>.Instance,
            asFirstFiledRevenueOptIn: optedIn ? new AsFirstFiledRevenueQuarterOptIn() : null
        );

    private EquityIssuer Issuer(string ticker)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker + " Company",
            Cik: ticker
        );
        _db.Add(issuer);
        return issuer;
    }

    private static FinancialConcept Concept(string tag) =>
        new()
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };

    private static EquiblesFinancialDbContext NewDb()
    {
        var db = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }
}
