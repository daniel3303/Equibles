using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The Q4-under-FY trap: SEC Company Facts embeds fourth-quarter flow facts in
/// the full-year duration, so income/cash-flow period='Q4' used to validate
/// off balance-sheet instants stamped (year, Q4) and then render a table of 30
/// dashes with "no line items were reported" — reading as if the company
/// reported nothing in Q4. Period availability must be scoped to the requested
/// statement's concepts, and a failed Q4 flow request must explain the filing
/// convention instead. An explicit Q4 request works the quarter out of the fiscal year where the
/// filings support it (Cal-Maine's fiscal 2026, June 2025 to May 2026, files no fourth quarter).
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialStatementToolsQ4AndScopingTests : ParadeDbMcpTestBase
{
    public FinancialStatementToolsQ4AndScopingTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialStatementTools Sut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

    private EquityIssuer AddApple()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        return stock;
    }

    private FinancialConcept AddConcept(string tag)
    {
        var c = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(c);
        return c;
    }

    private void AddFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int fy,
        SecFiscalPeriod period,
        FactPeriodType periodType,
        DateOnly periodStart,
        DateOnly periodEnd,
        decimal value,
        DateOnly filed,
        string accession
    )
    {
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = periodType,
                    PeriodStart = periodStart,
                    PeriodEnd = periodEnd,
                    Value = value,
                    FiscalYear = fy,
                    FiscalPeriod = period,
                    Form = DocumentType.TenK,
                    FiledDate = filed,
                    AccessionNumber = accession,
                }
            );
    }

    [Fact]
    public async Task GetFinancialStatement_Q4IncomeWithOnlyBalanceInstantsUnderQ4_ExplainsTheFilingConventionInsteadOfEmptyTable()
    {
        EquityIssuer stock = AddApple();
        var revenue = AddConcept("Revenues");
        var assets = AddConcept("Assets");
        // The annual income figure — Q4 flows live inside this duration.
        AddFact(
            stock,
            revenue,
            2023,
            SecFiscalPeriod.FullYear,
            FactPeriodType.Duration,
            new DateOnly(2022, 9, 25),
            new DateOnly(2023, 9, 30),
            383_000_000_000m,
            new DateOnly(2023, 11, 3),
            "aapl-fy23"
        );
        // A balance-sheet instant stamped (2023, Q4) — the row that used to
        // validate an income-statement Q4 request.
        AddFact(
            stock,
            assets,
            2023,
            SecFiscalPeriod.Q4,
            FactPeriodType.Instant,
            new DateOnly(2023, 9, 30),
            new DateOnly(2023, 9, 30),
            352_583_000_000m,
            new DateOnly(2023, 11, 3),
            "aapl-fy23"
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetFinancialStatement("AAPL", statement: "income", year: 2023, period: "Q4");

        result.Should().Contain("No discrete income statement lines are available for AAPL");
        result.Should().Contain("do not provide a reported fourth quarter");
        result.Should().Contain("Use period 'FY'");
        result.Should().NotContain("| Revenue |", "no table is rendered for an unavailable period");
        result
            .Should()
            .NotContain(
                "No line items of this statement were reported",
                "the misleading empty-table footnote is gone"
            );
    }

    [Fact]
    public async Task GetFinancialStatement_StatementWithNoIngestedLines_SaysSoInsteadOfClaimingNothingIngested()
    {
        EquityIssuer stock = AddApple();
        var assets = AddConcept("Assets");
        AddFact(
            stock,
            assets,
            2023,
            SecFiscalPeriod.FullYear,
            FactPeriodType.Instant,
            new DateOnly(2023, 9, 30),
            new DateOnly(2023, 9, 30),
            352_583_000_000m,
            new DateOnly(2023, 11, 3),
            "aapl-fy23"
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("AAPL", statement: "cashflow");

        result.Should().Contain("No cash flow line items have been ingested for AAPL");
        result
            .Should()
            .NotContain(
                "No structured financial facts have been ingested",
                "balance-sheet facts ARE ingested — only this statement is empty"
            );
    }

    [Fact]
    public async Task GetFinancialStatement_MixedFilingVintages_FlagsTheRestatementSpan()
    {
        EquityIssuer stock = AddApple();
        var revenue = AddConcept("Revenues");
        var netIncome = AddConcept("NetIncomeLoss");
        AddFact(
            stock,
            revenue,
            2023,
            SecFiscalPeriod.FullYear,
            FactPeriodType.Duration,
            new DateOnly(2022, 9, 25),
            new DateOnly(2023, 9, 30),
            383_000_000_000m,
            new DateOnly(2023, 11, 3),
            "aapl-fy23"
        );
        // Net income restated by a later filing — the statement now mixes
        // filing vintages and must say so.
        AddFact(
            stock,
            netIncome,
            2023,
            SecFiscalPeriod.FullYear,
            FactPeriodType.Duration,
            new DateOnly(2022, 9, 25),
            new DateOnly(2023, 9, 30),
            97_000_000_000m,
            new DateOnly(2025, 10, 31),
            "aapl-fy25-restate"
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("AAPL", statement: "income", year: 2023);

        result.Should().Contain("source filings span 2023-11-03 to 2025-10-31");
    }

    private EquityIssuer AddCalMaine()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "CALM",
            Name: "Cal-Maine Foods",
            Cik: "0000016160"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        return stock;
    }

    private void AddCalm(
        EquityIssuer stock,
        FinancialConcept concept,
        SecFiscalPeriod period,
        string start,
        string end,
        decimal value,
        string filed,
        string unit = "USD",
        int fiscalYear = 2026
    )
    {
        var annual = period == SecFiscalPeriod.FullYear;
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = unit,
                    PeriodType = start == end ? FactPeriodType.Instant : FactPeriodType.Duration,
                    PeriodStart = DateOnly.Parse(start),
                    PeriodEnd = DateOnly.Parse(end),
                    Value = value,
                    FiscalYear = fiscalYear,
                    FiscalPeriod = period,
                    Form = annual ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate = DateOnly.Parse(filed),
                    AccessionNumber = $"calm-{filed}",
                }
            );
    }

    // Revenue is filed under the contract tag for every quarter and under Revenues for the year;
    // net income under one tag; diluted EPS for each period, which no fourth quarter derives from.
    private async Task<EquityIssuer> SeedCalMaineIncome()
    {
        var stock = AddCalMaine();
        var contract = AddConcept("RevenueFromContractWithCustomerExcludingAssessedTax");
        var revenues = AddConcept("Revenues");
        var netIncome = AddConcept("NetIncomeLoss");
        var eps = AddConcept("EarningsPerShareDiluted");
        AddCalm(
            stock,
            contract,
            SecFiscalPeriod.Q1,
            "2025-06-01",
            "2025-08-30",
            922_602_000m,
            "2025-10-01"
        );
        AddCalm(
            stock,
            contract,
            SecFiscalPeriod.Q2,
            "2025-06-01",
            "2025-11-29",
            1_692_100_000m,
            "2026-01-07"
        );
        AddCalm(
            stock,
            contract,
            SecFiscalPeriod.Q2,
            "2025-08-31",
            "2025-11-29",
            769_498_000m,
            "2026-01-07"
        );
        AddCalm(
            stock,
            contract,
            SecFiscalPeriod.Q3,
            "2025-06-01",
            "2026-02-28",
            2_359_051_000m,
            "2026-04-01"
        );
        AddCalm(
            stock,
            contract,
            SecFiscalPeriod.Q3,
            "2025-11-30",
            "2026-02-28",
            666_951_000m,
            "2026-04-01"
        );
        AddCalm(
            stock,
            contract,
            SecFiscalPeriod.FullYear,
            "2025-06-01",
            "2026-05-30",
            2_911_632_000m,
            "2026-07-22"
        );
        AddCalm(
            stock,
            revenues,
            SecFiscalPeriod.FullYear,
            "2025-06-01",
            "2026-05-30",
            2_911_632_000m,
            "2026-07-22"
        );
        AddCalm(
            stock,
            netIncome,
            SecFiscalPeriod.Q1,
            "2025-06-01",
            "2025-08-30",
            199_340_000m,
            "2025-10-01"
        );
        AddCalm(
            stock,
            netIncome,
            SecFiscalPeriod.Q2,
            "2025-08-31",
            "2025-11-29",
            102_759_000m,
            "2026-01-07"
        );
        AddCalm(
            stock,
            netIncome,
            SecFiscalPeriod.Q3,
            "2025-11-30",
            "2026-02-28",
            50_459_000m,
            "2026-04-01"
        );
        AddCalm(
            stock,
            netIncome,
            SecFiscalPeriod.FullYear,
            "2025-06-01",
            "2026-05-30",
            316_682_000m,
            "2026-07-22"
        );
        AddCalm(
            stock,
            eps,
            SecFiscalPeriod.Q1,
            "2025-06-01",
            "2025-08-30",
            4.12m,
            "2025-10-01",
            "USD/shares"
        );
        AddCalm(
            stock,
            eps,
            SecFiscalPeriod.Q2,
            "2025-08-31",
            "2025-11-29",
            2.13m,
            "2026-01-07",
            "USD/shares"
        );
        AddCalm(
            stock,
            eps,
            SecFiscalPeriod.Q3,
            "2025-11-30",
            "2026-02-28",
            1.05m,
            "2026-04-01",
            "USD/shares"
        );
        AddCalm(
            stock,
            eps,
            SecFiscalPeriod.FullYear,
            "2025-06-01",
            "2026-05-30",
            6.55m,
            "2026-07-22",
            "USD/shares"
        );
        await DbContext.SaveChangesAsync();
        return stock;
    }

    [Fact]
    public async Task ExplicitQ4_CalmIncome()
    {
        await SeedCalMaineIncome();

        var result = await Sut()
            .GetFinancialStatement("CALM", statement: "income", year: 2026, period: "Q4");

        result.Should().Contain("FY2026 Q4");
        result
            .Should()
            .Contain(
                "| Revenue | $552,581,000 | USD | Derived quarter | 2026-03-01 | 2026-05-30 |"
            );
        result
            .Should()
            .MatchRegex(
                @"\| Net Income \| [^|]*35,876,000 \| USD \| Derived quarter \| 2026-03-01 \| 2026-05-30 \|"
            );
        result.Should().NotContain("USD/shares", "no per-share figure is derived");
        result.Should().Contain("or the fiscal year less Q1 through Q3 for Q4");
    }

    // Q4 with no year starts at the newest year. Newer years holding only their annual revenue
    // give no fourth quarter, so the answer falls back to fiscal 2026 and names the skipped period,
    // but only within the bounded attempts a defaulted request makes (five).
    [Theory]
    [InlineData(1, true)]
    [InlineData(5, false)]
    public async Task ExplicitQ4_NoYear_FallsBackWithinTheBoundedAttempts(
        int newerYears,
        bool reachesFiscal2026
    )
    {
        var stock = await SeedCalMaineIncome();
        var revenues = DbContext.Set<FinancialConcept>().Local.Single(c => c.Tag == "Revenues");
        foreach (var fiscalYear in Enumerable.Range(2027, newerYears))
        {
            AddCalm(
                stock,
                revenues,
                SecFiscalPeriod.FullYear,
                $"{fiscalYear - 1}-05-31",
                $"{fiscalYear}-05-30",
                3_000_000_000m,
                $"{fiscalYear}-07-22",
                fiscalYear: fiscalYear
            );
        }
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("CALM", statement: "income", period: "Q4");

        var newest = 2026 + newerYears;
        if (reachesFiscal2026)
        {
            result.Should().Contain("FY2026 Q4");
            result
                .Should()
                .Contain(
                    "| Revenue | $552,581,000 | USD | Derived quarter | 2026-03-01 | 2026-05-30 |"
                );
            result
                .Should()
                .Contain($"FY{newest} Q4 is newer but has no income statement line items");
        }
        else
        {
            result.Should().NotContain("Derived quarter");
            result.Should().Contain($"FY{newest} Q4");
        }
    }

    [Fact]
    public async Task ExplicitQ4_DefaultStillSelectsFY()
    {
        await SeedCalMaineIncome();

        var latest = await Sut().GetFinancialStatement("CALM", statement: "income");
        var latestOfYear = await Sut()
            .GetFinancialStatement("CALM", statement: "income", year: 2026);

        foreach (var result in new[] { latest, latestOfYear })
        {
            result.Should().Contain("FY2026 FY");
            result.Should().NotContain("Derived quarter");
        }
    }

    // Before the 10-K is filed there is no year to work the quarter out of.
    [Fact]
    public async Task ExplicitQ4_AsOf()
    {
        await SeedCalMaineIncome();

        var before = await Sut()
            .GetFinancialStatement(
                "CALM",
                statement: "income",
                year: 2026,
                period: "Q4",
                asOf: "2026-07-21"
            );
        var on = await Sut()
            .GetFinancialStatement(
                "CALM",
                statement: "income",
                year: 2026,
                period: "Q4",
                asOf: "2026-07-22"
            );

        before.Should().Contain("has no income statement data for 2026 Q4");
        before.Should().NotContain("552,581,000");
        on.Should()
            .Contain(
                "| Revenue | $552,581,000 | USD | Derived quarter | 2026-03-01 | 2026-05-30 |"
            );
        on.Should().Contain("| 2026-07-22 |");
    }

    [Fact]
    public async Task ExplicitQ4_CalmCumulativeCashFlow()
    {
        var stock = AddCalMaine();
        var operating = AddConcept("NetCashProvidedByUsedInOperatingActivities");
        AddCalm(
            stock,
            operating,
            SecFiscalPeriod.Q1,
            "2025-06-01",
            "2025-08-30",
            278_604_000m,
            "2025-10-01"
        );
        AddCalm(
            stock,
            operating,
            SecFiscalPeriod.Q2,
            "2025-06-01",
            "2025-11-29",
            373_357_000m,
            "2026-01-07"
        );
        AddCalm(
            stock,
            operating,
            SecFiscalPeriod.Q3,
            "2025-06-01",
            "2026-02-28",
            476_922_000m,
            "2026-04-01"
        );
        AddCalm(
            stock,
            operating,
            SecFiscalPeriod.FullYear,
            "2025-06-01",
            "2026-05-30",
            479_753_000m,
            "2026-07-22"
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetFinancialStatement("CALM", statement: "cashflow", year: 2026, period: "Q4");

        result
            .Should()
            .Contain(
                "| Operating Cash Flow | $2,831,000 | USD | Derived quarter | 2026-03-01 | 2026-05-30 |"
            );
    }

    // A worked-out net income is no evidence of a cash flow statement.
    [Fact]
    public async Task ExplicitQ4_CashFlowRequiresOwnLine()
    {
        await SeedCalMaineIncome();

        var result = await Sut()
            .GetFinancialStatement("CALM", statement: "cashflow", year: 2026, period: "Q4");

        result.Should().NotContain("| Net Income |");
        result.Should().Contain("No cash flow figures are held for CALM");
    }

    // The sheet stated at the year's end, kept under the Q4 label; a one-line instant dated after it
    // (a subsequent event) does not move it.
    [Fact]
    public async Task ExplicitQ4_CalmBalance()
    {
        var stock = AddCalMaine();
        var revenues = AddConcept("Revenues");
        var assets = AddConcept("Assets");
        var liabilities = AddConcept("Liabilities");
        AddCalm(
            stock,
            revenues,
            SecFiscalPeriod.FullYear,
            "2025-06-01",
            "2026-05-30",
            2_911_632_000m,
            "2026-07-22"
        );
        AddCalm(
            stock,
            assets,
            SecFiscalPeriod.FullYear,
            "2026-05-30",
            "2026-05-30",
            3_107_570_000m,
            "2026-07-22"
        );
        AddCalm(
            stock,
            liabilities,
            SecFiscalPeriod.FullYear,
            "2026-05-30",
            "2026-05-30",
            400_000_000m,
            "2026-07-22"
        );
        AddCalm(
            stock,
            assets,
            SecFiscalPeriod.FullYear,
            "2026-06-01",
            "2026-06-01",
            9_999_000_000m,
            "2026-07-22"
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetFinancialStatement("CALM", statement: "balance", year: 2026, period: "Q4");

        result.Should().Contain("FY2026 Q4");
        result
            .Should()
            .Contain(
                "| Total Assets | $3,107,570,000 | USD | Reported | 2026-05-30 | 2026-05-30 |"
            );
        result.Should().NotContain("9,999,000,000");
    }

    [Fact]
    public async Task ExplicitQ4_ReportedUnderFYWins()
    {
        var stock = await SeedCalMaineIncome();
        var revenues = DbContext.Set<FinancialConcept>().Local.Single(c => c.Tag == "Revenues");
        AddCalm(
            stock,
            revenues,
            SecFiscalPeriod.FullYear,
            "2026-03-01",
            "2026-05-30",
            552_000_000m,
            "2026-07-22"
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetFinancialStatement("CALM", statement: "income", year: 2026, period: "Q4");

        result
            .Should()
            .Contain("| Revenue | $552,000,000 | USD | Reported | 2026-03-01 | 2026-05-30 |");
        result.Should().NotContain("552,581,000");
    }
}
