using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

// HSBC's recorded shape: a 20-F full year, then a 6-K half year whose income flows are six-month spans
// stamped Q2 with no Q1 to subtract, so no discrete second quarter exists. Alone, without the half of the
// year before beside it, such a 6-K does not show that the company reports by half-years.
[Collection(ParadeDbCollection.Name)]
public class FinancialStatementToolsHalfYearFilerTests : ParadeDbMcpTestBase
{
    public FinancialStatementToolsHalfYearFilerTests(ParadeDbFixture fixture)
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

    [Fact]
    public async Task DefaultIncomeStatement_HalfYearOnlyQuarter_ShowsTheLatestFullYearAndNamesTheSkippedPeriod()
    {
        await SeedHsbc();

        using var scope = McpResultCapture.Begin();
        var result = await Sut().GetFinancialStatement("HSBC", statement: "income");

        result.Should().Contain("Income Statement for HSBC (Hsbc Holdings PLC) — FY2025 FY:");
        // The skipped half has figures, just none a quarterly statement can show, so the card never says "none yet".
        scope
            .Get<FinancialStatementCapture>()
            .Notes[0]
            .Should()
            .Be("FY2026 Q2 is newer, but none of its income statement figures can be shown here.");
        result
            .Should()
            .Contain("| Net Income | $23,131,000,000 | USD | Reported | 2025-01-01 | 2025-12-31 |");
        result.Should().Contain("| Pretax Income | $29,907,000,000 |");
        result
            .Should()
            .Contain(
                "_FY2026 Q2 is newer but has no income statement line items this tool can show, so "
                    + "the newest period that has them is shown._"
            );
        result
            .Should()
            .NotContain("15,321,000,000", "a six-month span is never shown as a quarter");
    }

    [Fact]
    public async Task ExplicitHalfYearQuarter_SaysItsFlowsAreYearToDate()
    {
        await SeedHsbc();

        var result = await Sut()
            .GetFinancialStatement("HSBC", statement: "income", year: 2026, period: "Q2");

        result
            .Should()
            .Be(
                "HSBC has no discrete-quarter income statement line items for FY2026 Q2: its flows are "
                    + "cumulative spans from which no discrete quarter can be formed. Use period 'FY' for "
                    + "annual figures."
            );
    }

    // HSBC's own filings: each half-year report states the half beside the one a year earlier.
    [Fact]
    public async Task DefaultIncomeStatement_ReportedHalfYear_IsTheNewestStatement()
    {
        await SeedRecorded("HSBC", "HSBC");

        var result = await Sut().GetFinancialStatement("HSBC", statement: "income");

        result
            .Should()
            .Contain("— FY2026 H1:")
            .And.Contain(
                "| Net Income | $15,321,000,000 | USD | Reported | 2026-01-01 | 2026-06-30 |"
            )
            .And.Contain("_All flow rows span one half-year._")
            .And.NotContain("is newer but");
    }

    [Fact]
    public async Task ExplicitSecondQuarter_ReportedHalfYear_NamesTheHalfOnRecord()
    {
        await SeedRecorded("HSBC", "HSBC");

        var result = await Sut()
            .GetFinancialStatement("HSBC", statement: "income", year: 2026, period: "Q2");

        result
            .Should()
            .Be(
                "HSBC has no discrete-quarter income statement line items for FY2026 Q2: its flows are "
                    + "cumulative spans from which no discrete quarter can be formed. The half-year from "
                    + "2026-01-01 to 2026-06-30 is on record: use period 'H1'."
            );
    }

    // HSBC states the second half of its profit and not that of its revenue.
    [Fact]
    public async Task SecondHalf_IsStatedOrWorkedOutLineByLine()
    {
        await SeedRecorded("HSBC", "HSBC");

        var result = await Sut()
            .GetFinancialStatement("HSBC", statement: "income", year: 2025, period: "H2");

        result
            .Should()
            .Contain("— FY2025 H2:")
            .And.Contain(
                "| Net Income | $10,690,000,000 | USD | Reported | 2025-07-01 | 2025-12-31 |"
            )
            .And.Contain(
                "| Revenue | $34,152,000,000 | USD | Derived half-year | 2025-07-01 | 2025-12-31 |"
            )
            .And.Contain("Derived half-year figures are the fiscal year less its first half.");
    }

    // The year and the first half show the owners' profit, so their second half does too, though the filing states
    // the whole group's (2,014) and not theirs.
    [Fact]
    public async Task SecondHalf_StatedForAnotherMeasureOnly_IsWorkedOutForTheOneShown()
    {
        await SeedRecorded("Sanofi", "SNY");

        var result = await Sut()
            .GetFinancialStatement("SNY", statement: "income", year: 2025, period: "H2");

        result
            .Should()
            .Contain(
                "| Net Income | 2,001,000,000 | EUR | Derived half-year | 2025-07-01 | 2025-12-31 |"
            );
    }

    [Fact]
    public async Task SecondHalf_YearNotYetReported_NamesTheFirstHalfAsTheNewest()
    {
        await SeedRecorded("HSBC", "HSBC");

        var result = await Sut()
            .GetFinancialStatement("HSBC", statement: "income", year: 2026, period: "H2");

        result
            .Should()
            .Be("HSBC has no income statement data for 2026 H2. Latest available: FY2026 H1.");
    }

    // Diversified Energy moved to 10-Qs in 2026, and they state 2025 by quarters: only a reader of an earlier day
    // gets the first half of 2025.
    [Fact]
    public async Task FirstHalf_CompanyThatMovedToTenQs_StandsOnlyBeforeTheyWereFiled()
    {
        await SeedRecorded("Diversified Energy", "DEC");

        var then = await Sut()
            .GetFinancialStatement("DEC", statement: "income", asOf: "2025-12-31");
        var now = await Sut()
            .GetFinancialStatement("DEC", statement: "income", year: 2025, period: "H1");

        then.Should()
            .Contain("— FY2025 H1:")
            .And.Contain("| Revenue | $778,065,000 | USD | Reported | 2025-01-01 | 2025-06-30 |");
        now.Should()
            .Be("DEC has no income statement data for 2025 H1. Latest available: FY2026 Q3.");
    }

    // With a first quarter of the profit on record the year reads by quarters, and its half shows on request the
    // lines that have no quarter.
    [Fact]
    public async Task DefaultIncomeStatement_YearWithAQuarterBesideItsHalf_StaysOnTheQuarter()
    {
        var hsbc = await SeedRecorded("HSBC", "HSBC");
        DbContext
            .Set<FinancialFact>()
            .Add(
                Fact(
                    hsbc,
                    DbContext.Set<FinancialConcept>().Local.Single(c => c.Tag == "ProfitLoss"),
                    2026,
                    SecFiscalPeriod.Q1,
                    new(2026, 1, 1),
                    new(2026, 3, 31),
                    7_000_000_000m,
                    (DocumentType.SixK, new DateOnly(2026, 5, 5), "0001089113-26-000018")
                )
            );
        await DbContext.SaveChangesAsync();

        var latest = await Sut().GetFinancialStatement("HSBC", statement: "income");
        var half = await Sut()
            .GetFinancialStatement("HSBC", statement: "income", year: 2026, period: "H1");

        latest
            .Should()
            .Contain("— FY2026 Q2:")
            .And.Contain(
                "| Net Income | $8,321,000,000 | USD | Derived quarter | 2026-04-01 | 2026-06-30 |"
            )
            .And.NotContain("is newer but");
        half.Should().Contain("| Revenue | $37,742,000,000 |").And.NotContain("| Net Income |");
    }

    // A balance has no span: the first half's sheet is the one at its end, the second half's the year-end one.
    [Theory]
    [InlineData(null, null, "FY2026 H1", "3,438,161,000,000")]
    [InlineData(2026, "H1", "FY2026 H1", "3,438,161,000,000")]
    [InlineData(2025, "H2", "FY2025 H2", "3,233,034,000,000")]
    public async Task BalanceSheet_ReportedHalfYear_IsTheSheetAtTheEndOfTheHalf(
        int? year,
        string period,
        string shown,
        string totalAssets
    )
    {
        var hsbc = await SeedRecorded("HSBC", "HSBC");
        var assets = Ifrs("Assets");
        DbContext.Set<FinancialConcept>().Add(assets);
        DbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(
                    hsbc,
                    assets,
                    2025,
                    SecFiscalPeriod.FullYear,
                    new(2025, 12, 31),
                    new(2025, 12, 31),
                    3_233_034_000_000m,
                    FullYear
                ),
                Fact(
                    hsbc,
                    assets,
                    2026,
                    SecFiscalPeriod.Q2,
                    new(2026, 6, 30),
                    new(2026, 6, 30),
                    3_438_161_000_000m,
                    HalfYear
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetFinancialStatement("HSBC", statement: "balance", year: year, period: period);

        result
            .Should()
            .Contain($"— {shown}:")
            .And.Contain($"| Total Assets | ${totalAssets} |")
            .And.NotContain("span one half-year");
    }

    // The owners' profit is tagged as a loss that the report's own total and minority share refute: the half-year row
    // is a copy of the corrected figure and says so too.
    [Fact]
    public async Task FirstHalf_OwnersProfitTaggedWithTheOppositeSign_SaysItsSignWasCorrected()
    {
        var filer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "SIGN",
            Name: "Mis-signed Filer PLC",
            Cik: "0000000779"
        );
        var owners = Ifrs("ProfitLossAttributableToOwnersOfParent");
        var total = Ifrs("ProfitLoss");
        var minority = Ifrs("ProfitLossAttributableToNoncontrollingInterests");
        DbContext.Set<EquityIssuer>().Add(filer);
        DbContext.Set<FinancialConcept>().AddRange(owners, total, minority);
        void Add(int year, SecFiscalPeriod period, DateOnly end, decimal ownersProfit) =>
            DbContext
                .Set<FinancialFact>()
                .AddRange(
                    new[]
                    {
                        (Concept: owners, Value: -ownersProfit),
                        (Concept: total, Value: ownersProfit + 5m),
                        (Concept: minority, Value: 5m),
                    }.Select(figure =>
                        Fact(
                            filer,
                            figure.Concept,
                            year,
                            period,
                            new(year, 1, 1),
                            end,
                            figure.Value * 1_000_000m,
                            period == SecFiscalPeriod.FullYear
                                ? (DocumentType.TwentyF, new DateOnly(2025, 3, 20), "sign-20f")
                                : (DocumentType.SixK, new DateOnly(2025, 8, 20), "sign-6k")
                        )
                    )
                );
        Add(2024, SecFiscalPeriod.FullYear, new(2024, 12, 31), 190m);
        Add(2024, SecFiscalPeriod.Q2, new(2024, 6, 30), 85m);
        Add(2025, SecFiscalPeriod.Q2, new(2025, 6, 30), 95m);
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetFinancialStatement("SIGN", statement: "income", year: 2025, period: "H1");

        result
            .Should()
            .Contain("| Net Income | $95,000,000 | USD | Reported | 2025-01-01 | 2025-06-30 |")
            .And.Contain(OwnersProfitSign.NegatedNote);
    }

    // The half-year balance sheet is a real point-in-time statement, so the default keeps it.
    [Fact]
    public async Task DefaultBalanceSheet_HalfYearInstants_StillDefaultsToTheHalfYear()
    {
        await SeedHsbc();

        var result = await Sut().GetFinancialStatement("HSBC", statement: "balance");

        result.Should().Contain("Balance Sheet for HSBC (Hsbc Holdings PLC) — FY2026 Q2:");
        result.Should().Contain("| Total Assets | $3,438,161,000,000 |");
        result.Should().NotContain("is newer but has no");
    }

    // A quarterly filer's newest Q2 renders by subtracting Q1 from the six-month cash flow, so the
    // default stays on it with no note.
    [Fact]
    public async Task DefaultCashFlow_NewestQuarterDerivedFromYearToDate_StaysOnItWithoutANote()
    {
        var filer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "QTRF",
            Name: "Quarterly Filer Inc",
            Cik: "0000000777"
        );
        var operating = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "NetCashProvidedByUsedInOperatingActivities",
            Label = "Operating cash flow",
        };
        var tenQ = (DocumentType.TenQ, new DateOnly(2026, 8, 1), "0000000777-26-000002");
        DbContext.Set<EquityIssuer>().Add(filer);
        DbContext.Set<FinancialConcept>().Add(operating);
        DbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(
                    filer,
                    operating,
                    2026,
                    SecFiscalPeriod.Q1,
                    new(2026, 1, 1),
                    new(2026, 3, 31),
                    400m,
                    tenQ,
                    "USD"
                ),
                Fact(
                    filer,
                    operating,
                    2026,
                    SecFiscalPeriod.Q2,
                    new(2026, 1, 1),
                    new(2026, 6, 30),
                    1_000m,
                    tenQ,
                    "USD"
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("QTRF", statement: "cashflow");

        result.Should().Contain("— FY2026 Q2:");
        result
            .Should()
            .Contain(
                "| Operating Cash Flow | $600 | USD | Derived quarter | 2026-04-01 | 2026-06-30 |"
            );
        result.Should().NotContain("is newer but");
    }

    // Happy Belly Food Group's first quarter of 2026 as its facts stood on 2026-11-09: revenue and
    // net loss from the income statement, no cash flow line. The cash flow template's Net Income
    // row then rendered alone, as if it were the statement.
    [Fact]
    public async Task CashFlow_FactsHoldingOnlyNetIncome_SayNoCashFlowFiguresAreHeld()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "HBFG",
            Name: "Happy Belly Food Group Inc.",
            Cik: "0000000778"
        );
        var profit = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "ProfitLoss",
            Label = "Profit (loss)",
        };
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "Revenue",
            Label = "Revenue",
        };
        var interim = (DocumentType.SixK, new DateOnly(2026, 5, 12), "interim-2026-q1");
        DbContext.Set<EquityIssuer>().Add(issuer);
        DbContext.Set<FinancialConcept>().AddRange(profit, revenue);
        DbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(
                    issuer,
                    profit,
                    2026,
                    SecFiscalPeriod.Q1,
                    new(2026, 1, 1),
                    new(2026, 3, 31),
                    -4_678_613m,
                    interim,
                    "CAD"
                ),
                Fact(
                    issuer,
                    revenue,
                    2026,
                    SecFiscalPeriod.Q1,
                    new(2026, 1, 1),
                    new(2026, 3, 31),
                    5_963_090m,
                    interim,
                    "CAD"
                )
            );
        await DbContext.SaveChangesAsync();

        var cashFlow = await Sut().GetFinancialStatement("HBFG", statement: "cashflow");
        var income = await Sut().GetFinancialStatement("HBFG", statement: "income");

        cashFlow
            .Should()
            .Be(
                "No cash flow figures are held for HBFG for FY2026 Q1: its facts for that year state "
                    + "no operating, investing or financing cash flow line. Use statement 'income' or "
                    + "'balance' for the figures held."
            );
        income
            .Should()
            .Contain("| Net Income |")
            .And.Contain("4,678,613")
            .And.Contain("— FY2026 Q1:");
    }

    // A period-only request may take an older year's quarter, and says which newer one it passed over.
    [Fact]
    public async Task PeriodOnlyRequest_FallsBackToTheNewestYearWhoseQuarterRenders()
    {
        await SeedHsbc();
        var profit = await DbContext
            .Set<FinancialConcept>()
            .SingleAsync(c => c.Tag == "ProfitLoss");
        var hsbc = await DbContext
            .Set<EquityIssuer>()
            .SingleAsync(i => i.Name == "Hsbc Holdings PLC");
        DbContext
            .Set<FinancialFact>()
            .Add(
                Fact(
                    hsbc,
                    profit,
                    2025,
                    SecFiscalPeriod.Q2,
                    new(2025, 4, 1),
                    new(2025, 6, 30),
                    6_000_000_000m,
                    HalfYear
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("HSBC", statement: "income", period: "Q2");

        result.Should().Contain("— FY2025 Q2:").And.Contain("| Net Income | $6,000,000,000 |");
        result
            .Should()
            .Contain(
                "_FY2026 Q2 is newer but has no income statement line items this tool can show"
            );
    }

    // Two six-month Q2 buckets, so the newest period's reason must win over the last one tried.
    [Fact]
    public async Task PeriodOnlyRequest_EveryCandidateEmpty_ReturnsTheNewestPeriodsReason()
    {
        await SeedHsbc();
        var profit = await DbContext
            .Set<FinancialConcept>()
            .SingleAsync(c => c.Tag == "ProfitLoss");
        var hsbc = await DbContext
            .Set<EquityIssuer>()
            .SingleAsync(i => i.Name == "Hsbc Holdings PLC");
        DbContext
            .Set<FinancialFact>()
            .Add(
                Fact(
                    hsbc,
                    profit,
                    2025,
                    SecFiscalPeriod.Q2,
                    new(2025, 1, 1),
                    new(2025, 6, 30),
                    15_000_000_000m,
                    HalfYear
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("HSBC", statement: "income", period: "Q2");

        result
            .Should()
            .StartWith("HSBC has no discrete-quarter income statement line items for FY2026 Q2:");
    }

    private async Task<EquityIssuer> SeedRecorded(string company, string ticker)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: company,
            Cik: "0000000780"
        );
        var recorded = Equibles.TestSupport.RecordedHalfYears.Of(company, issuerId: issuer.Id);
        DbContext.Set<EquityIssuer>().Add(issuer);
        DbContext.Set<FinancialConcept>().AddRange(recorded.Concepts);
        DbContext.Set<FinancialFact>().AddRange(recorded.Facts);
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private async Task SeedHsbc()
    {
        var hsbc = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "HSBC",
            Name: "Hsbc Holdings PLC",
            Cik: "0001089113"
        );
        var profit = Ifrs("ProfitLoss");
        var pretax = Ifrs("ProfitLossBeforeTax");
        var assets = Ifrs("Assets");
        DbContext.Set<EquityIssuer>().Add(hsbc);
        DbContext.Set<FinancialConcept>().AddRange(profit, pretax, assets);
        DbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(
                    hsbc,
                    profit,
                    2025,
                    SecFiscalPeriod.FullYear,
                    new(2025, 1, 1),
                    new(2025, 12, 31),
                    23_131_000_000m,
                    FullYear
                ),
                Fact(
                    hsbc,
                    pretax,
                    2025,
                    SecFiscalPeriod.FullYear,
                    new(2025, 1, 1),
                    new(2025, 12, 31),
                    29_907_000_000m,
                    FullYear
                ),
                Fact(
                    hsbc,
                    assets,
                    2025,
                    SecFiscalPeriod.FullYear,
                    new(2025, 12, 31),
                    new(2025, 12, 31),
                    3_233_034_000_000m,
                    FullYear
                ),
                Fact(
                    hsbc,
                    profit,
                    2026,
                    SecFiscalPeriod.Q2,
                    new(2026, 1, 1),
                    new(2026, 6, 30),
                    15_321_000_000m,
                    HalfYear
                ),
                Fact(
                    hsbc,
                    pretax,
                    2026,
                    SecFiscalPeriod.Q2,
                    new(2026, 1, 1),
                    new(2026, 6, 30),
                    19_522_000_000m,
                    HalfYear
                ),
                Fact(
                    hsbc,
                    assets,
                    2026,
                    SecFiscalPeriod.Q2,
                    new(2026, 6, 30),
                    new(2026, 6, 30),
                    3_438_161_000_000m,
                    HalfYear
                )
            );
        await DbContext.SaveChangesAsync();
    }

    private static readonly (DocumentType Form, DateOnly Filed, string Accession) FullYear = (
        DocumentType.TwentyF,
        new DateOnly(2026, 2, 26),
        "0001089113-26-000010"
    );

    private static readonly (DocumentType Form, DateOnly Filed, string Accession) HalfYear = (
        DocumentType.SixK,
        new DateOnly(2026, 8, 4),
        "0001089113-26-000025"
    );

    private static FinancialConcept Ifrs(string tag) =>
        new()
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = tag,
            Label = tag,
        };

    private static FinancialFact Fact(
        EquityIssuer issuer,
        FinancialConcept concept,
        int fiscalYear,
        SecFiscalPeriod period,
        DateOnly start,
        DateOnly end,
        decimal value,
        (DocumentType Form, DateOnly Filed, string Accession) filing,
        string unit = "USD"
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = issuer.Id,
            FinancialConceptId = concept.Id,
            Unit = unit,
            PeriodType = start == end ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = value,
            FiscalYear = fiscalYear,
            FiscalPeriod = period,
            Form = filing.Form,
            FiledDate = filing.Filed,
            AccessionNumber = filing.Accession,
        };
}
