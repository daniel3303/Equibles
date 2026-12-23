using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class FinancialStatementToolsTests : ParadeDbMcpTestBase
{
    public FinancialStatementToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialStatementTools Sut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(DbContext)
        );

    private static EquityIssuer Apple() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );

    [Fact]
    public async Task GetFinancialStatement_UnknownTicker_ReturnsNotFound()
    {
        var result = await Sut().GetFinancialStatement("ZZZZ");

        result.Should().Be("Stock 'ZZZZ' not found.");
    }

    [Fact]
    public async Task GetFinancialStatement_UnknownStatement_ReturnsGuidance()
    {
        DbContext.Set<EquityIssuer>().Add(Apple());
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("AAPL", statement: "wat");

        result.Should().Contain("Unknown statement 'wat'");
    }

    [Fact]
    public async Task GetFinancialStatement_NoFacts_SaysItIsACoverageGap()
    {
        DbContext.Set<EquityIssuer>().Add(Apple());
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("AAPL", statement: "income");

        result
            .Should()
            .Contain(
                "No reported financial statements are held for AAPL. This is a gap in coverage, not a failed call"
            );
    }

    [Fact]
    public async Task GetFinancialStatement_SeededIncomeStatement_RendersLatestFiledTableAndDefaultsToLatest()
    {
        EquityIssuer stock = Apple();
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().Add(revenue);
        DbContext
            .Set<FinancialFact>()
            .AddRange(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = revenue.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2023, 1, 1),
                    PeriodEnd = new DateOnly(2023, 12, 31),
                    Value = 383_000_000_000m,
                    FiscalYear = 2023,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenK,
                    FiledDate = new DateOnly(2024, 1, 15),
                    AccessionNumber = "0000320193-24-000001",
                },
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = revenue.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2023, 1, 1),
                    PeriodEnd = new DateOnly(2023, 12, 31),
                    Value = 400_000_000_000m,
                    FiscalYear = 2023,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenK,
                    FiledDate = new DateOnly(2024, 6, 1),
                    AccessionNumber = "0000320193-24-000099",
                }
            );
        await DbContext.SaveChangesAsync();

        // No year/period given — must default to the latest reported period.
        using var scope = McpResultCapture.Begin();
        var result = await Sut().GetFinancialStatement("AAPL", statement: "income");

        var capture = scope.Get<FinancialStatementCapture>();
        capture.FiscalYear.Should().Be(2023);
        capture.Period.Should().Be(SecFiscalPeriod.FullYear);
        capture.Lines.Should().ContainSingle();
        capture.Lines[0].Label.Should().Be("Revenue");
        capture.Lines[0].Concept.Should().Be("revenue");
        capture.Lines[0].Fact.Value.Should().Be(400_000_000_000m);
        capture.Notes.Should().Contain("Lines the company did not report are left out.");

        result.Should().Contain("Income Statement for AAPL (Apple Inc.) — FY2023 FY:");
        result.Should().Contain("| Revenue | $400,000,000,000 | USD |");
        result.Should().NotContain("$383,000,000,000", "the latest-filed restatement wins");
        // Curated concepts the company never reported are omitted (dash-only
        // template rows are token noise), with one note flagging the omission.
        result.Should().NotContain("| Net Income |");
        result
            .Should()
            .Contain("_Line items the filer did not report for this period are omitted._");
    }

    [Fact]
    public async Task GetFinancialStatement_PeriodEndingAfterItsFilingDate_IsNeverTheDefaultPeriod()
    {
        EquityIssuer stock = Apple();
        var amortization = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "AmortizationOfIntangibleAssets",
            Label = "Amortization of Intangibles",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().Add(amortization);
        // One 10-K reports FY2023 and tags its expected amortization through FY2028.
        foreach (var fiscalYear in new[] { 2023, 2028 })
        {
            DbContext
                .Set<FinancialFact>()
                .Add(
                    new FinancialFact
                    {
                        Id = Guid.NewGuid(),
                        EquityIssuerId = stock.Id,
                        FinancialConceptId = amortization.Id,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = new DateOnly(fiscalYear - 1, 10, 1),
                        PeriodEnd = new DateOnly(fiscalYear, 9, 30),
                        Value = 7_000m,
                        FiscalYear = fiscalYear,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Form = DocumentType.TenK,
                        FiledDate = new DateOnly(2023, 12, 1),
                        AccessionNumber = "0000827876-23-000045",
                    }
                );
        }
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("AAPL", statement: "income");

        result.Should().Contain("Income Statement for AAPL (Apple Inc.) — FY2023 FY:");
        result.Should().NotContain("FY2028");
    }

    private async Task SeedRevenue(
        EquityIssuer stock,
        FinancialConcept concept,
        int fiscalYear,
        SecFiscalPeriod period,
        decimal value,
        string unit,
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
                    Unit = unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(fiscalYear, 1, 1),
                    PeriodEnd = new DateOnly(fiscalYear, 12, 31),
                    Value = value,
                    FiscalYear = fiscalYear,
                    FiscalPeriod = period,
                    Form = DocumentType.TenK,
                    FiledDate = new DateOnly(fiscalYear + 1, 2, 1),
                    AccessionNumber = accession,
                }
            );
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task GetFinancialStatement_ExplicitPeriodNeverReported_DoesNotSilentlyFallBack()
    {
        EquityIssuer stock = Apple();
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().Add(revenue);
        // Only an annual figure exists.
        await SeedRevenue(
            stock,
            revenue,
            2023,
            SecFiscalPeriod.FullYear,
            400_000_000_000m,
            "USD",
            "a-fy"
        );

        var result = await Sut()
            .GetFinancialStatement("AAPL", statement: "income", year: 2023, period: "Q2");

        result.Should().Contain("has no income statement data for 2023 Q2");
        result.Should().Contain("Latest available: FY2023 FY");
        result
            .Should()
            .NotContain(
                "$400,000,000,000",
                "Q2 was requested but never reported — the annual figure must not be substituted"
            );
    }

    [Fact]
    public async Task GetFinancialStatement_MultipleYears_DefaultsToLatestAnnual()
    {
        EquityIssuer stock = Apple();
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().Add(revenue);
        await SeedRevenue(
            stock,
            revenue,
            2022,
            SecFiscalPeriod.FullYear,
            300_000_000_000m,
            "USD",
            "a-2022"
        );
        await SeedRevenue(
            stock,
            revenue,
            2023,
            SecFiscalPeriod.FullYear,
            400_000_000_000m,
            "USD",
            "a-2023"
        );

        var result = await Sut().GetFinancialStatement("AAPL", statement: "income");

        result.Should().Contain("FY2023 FY:");
        result.Should().Contain("$400,000,000,000");
        result.Should().NotContain("$300,000,000,000", "the latest year is the default");
    }

    [Fact]
    public async Task GetFinancialStatement_PerShareUnit_FormatsWithCents()
    {
        EquityIssuer stock = Apple();
        var eps = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "EarningsPerShareDiluted",
            Label = "EarningsPerShareDiluted",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().Add(eps);
        await SeedRevenue(stock, eps, 2023, SecFiscalPeriod.FullYear, 6.13m, "USD/shares", "a-eps");

        var result = await Sut().GetFinancialStatement("AAPL", statement: "income");

        result.Should().Contain("| EPS (Diluted) | $6.13 | USD/shares |");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetFinancialStatement_PerShareLine_RestatesAcrossSplitWithoutChangingDollarLines(
        bool attributed
    )
    {
        EquityIssuer stock = Apple();
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenue",
        };
        var dilutedEps = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "EarningsPerShareDiluted",
            Label = "Diluted EPS",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().AddRange(revenue, dilutedEps);
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = attributed ? stock.Presentation.EquityListingId : null,
                    PriceSeriesTicker = attributed ? stock.Presentation.Listing.Ticker : null,
                    EffectiveDate = new DateOnly(2022, 6, 1),
                    Numerator = 4m,
                    Denominator = 1m,
                }
            );
        await SeedRevenue(
            stock,
            revenue,
            2021,
            SecFiscalPeriod.FullYear,
            100_000_000m,
            "USD",
            "revenue"
        );
        await SeedRevenue(
            stock,
            dilutedEps,
            2021,
            SecFiscalPeriod.FullYear,
            8m,
            "USD/shares",
            "eps"
        );

        var result = await Sut().GetFinancialStatement("AAPL", statement: "income", year: 2021);

        result.Should().Contain("| Revenue | $100,000,000 | USD |");
        if (attributed)
        {
            result.Should().Contain("| EPS (Diluted) | $2.00 | USD/shares |");
            result.Should().Contain("are split-adjusted to today's share basis");
        }
        else
        {
            result.Should().Contain("| EPS (Diluted) | $8.00 (as filed) | USD/shares |");
            result.Should().Contain("split attribution is unresolved");
            result.Should().NotContain("are split-adjusted to today's share basis");
        }
    }

    [Fact]
    public async Task GetFinancialStatement_QuarterlyFlows_ShowExactSpansAndDropEarlierEndpoint()
    {
        EquityIssuer stock = Apple();
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenue",
        };
        var netIncome = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "NetIncomeLoss",
            Label = "Net income",
        };
        var grossProfit = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "GrossProfit",
            Label = "Gross profit",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().AddRange(revenue, netIncome, grossProfit);

        var report = FactDocumentSeed.Filing(stock, DocumentType.TenQ, "Q2 revenue 25 million");
        var prior = FactDocumentSeed.Filing(stock, DocumentType.TenQ, "Q1 income 3 million");
        FinancialFact Fact(
            FinancialConcept concept,
            DateOnly start,
            DateOnly end,
            decimal value,
            string accession,
            SecFiscalPeriod fiscalPeriod = SecFiscalPeriod.Q2
        ) =>
            new()
            {
                EquityIssuerId = stock.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = start,
                PeriodEnd = end,
                Value = value,
                FiscalYear = 2025,
                FiscalPeriod = fiscalPeriod,
                Form = DocumentType.TenQ,
                FiledDate = new DateOnly(2025, 8, 1),
                AccessionNumber = accession,
                Document = fiscalPeriod == SecFiscalPeriod.Q1 ? prior : report,
            };

        DbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(
                    revenue,
                    new DateOnly(2025, 4, 1),
                    new DateOnly(2025, 6, 30),
                    25_000_000m,
                    "revenue"
                ),
                Fact(
                    netIncome,
                    new DateOnly(2025, 1, 1),
                    new DateOnly(2025, 3, 31),
                    3_000_000m,
                    "net-income-q1",
                    SecFiscalPeriod.Q1
                ),
                Fact(
                    netIncome,
                    new DateOnly(2025, 1, 1),
                    new DateOnly(2025, 6, 30),
                    4_000_000m,
                    "net-income-ytd"
                ),
                Fact(
                    grossProfit,
                    new DateOnly(2025, 1, 1),
                    new DateOnly(2025, 3, 31),
                    99_000_000m,
                    "stale-end"
                )
            );
        await DbContext.SaveChangesAsync();

        using var scope = McpResultCapture.Begin();
        var result = await Sut()
            .GetFinancialStatement("AAPL", statement: "income", year: 2025, period: "Q2");

        result
            .Should()
            .Contain("| Revenue | $25,000,000 | USD | Reported | 2025-04-01 | 2025-06-30 |");
        result
            .Should()
            .Contain(
                "| Net Income | $1,000,000 | USD | Derived quarter | 2025-04-01 | 2025-06-30 |"
            );
        var lines = scope.Get<FinancialStatementCapture>().Lines;
        lines.Single(line => line.Label == "Revenue").Fact.DocumentId.Should().Be(report.Id);
        lines.Single(line => line.Label == "Net Income").Fact.DocumentId.Should().BeNull();
        result.Should().Contain("| documentId |").And.Contain("SearchDocument");
        result
            .Split('\n')
            .Single(line => line.StartsWith("| Revenue |"))
            .Should()
            .EndWith($"| {report.Id} |");
        result
            .Split('\n')
            .Single(line => line.StartsWith("| Net Income |"))
            .Should()
            .EndWith("|  |");
        result.Should().NotContain(prior.Id.ToString());
        result.Should().NotContain("$99,000,000");
        result.Should().Contain("All flow rows span one discrete quarter");
    }

    [Fact]
    public async Task GetFinancialStatement_LaterProxyDuplicate_DoesNotOutrankTenK()
    {
        EquityIssuer stock = Apple();
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenue",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().Add(revenue);
        await SeedRevenue(
            stock,
            revenue,
            2023,
            SecFiscalPeriod.FullYear,
            383_285_000_000m,
            "USD",
            "ten-k"
        );
        var proxy = await DbContext
            .Set<FinancialFact>()
            .SingleAsync(f => f.AccessionNumber == "ten-k");
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    EquityIssuerId = proxy.EquityIssuerId,
                    FinancialConceptId = proxy.FinancialConceptId,
                    Unit = proxy.Unit,
                    PeriodType = proxy.PeriodType,
                    PeriodStart = proxy.PeriodStart,
                    PeriodEnd = proxy.PeriodEnd,
                    Value = 383_000_000_000m,
                    FiscalYear = proxy.FiscalYear,
                    FiscalPeriod = proxy.FiscalPeriod,
                    Form = DocumentType.Def14A,
                    FiledDate = proxy.FiledDate.AddMonths(2),
                    AccessionNumber = "proxy",
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetFinancialStatement("AAPL", statement: "income", year: 2023, period: "FY");

        result.Should().Contain("$383,285,000,000");
        result.Should().Contain("| 10-K |");
        result.Should().NotContain("$383,000,000,000");
    }

    [Fact]
    public async Task GetFinancialStatement_OverlongLatestStampDoesNotBecomeTheDefaultPeriod()
    {
        EquityIssuer stock = Apple();
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenue",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().Add(revenue);
        await SeedRevenue(
            stock,
            revenue,
            2024,
            SecFiscalPeriod.FullYear,
            120m,
            "USD",
            "valid-fy24"
        );
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = revenue.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2003, 5, 13),
                    PeriodEnd = new DateOnly(2025, 1, 24),
                    Value = 9_999m,
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenQ,
                    FiledDate = new DateOnly(2025, 2, 1),
                    AccessionNumber = "overlong-fy25",
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialStatement("AAPL", statement: "income");

        result.Should().Contain("FY2024 FY:");
        result.Should().Contain("| Revenue | $120 | USD |");
        result.Should().NotContain("$9,999");
    }

    [Fact]
    public async Task GetFinancialStatement_OverlongPreferredTagCannotHideAValidVariant()
    {
        EquityIssuer stock = Apple();
        var preferred = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "ResearchAndDevelopmentExpense",
        };
        var variant = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "ResearchAndDevelopmentExpenseSoftwareExcludingAcquiredInProcessCost",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().AddRange(preferred, variant);

        FinancialFact Fact(
            FinancialConcept concept,
            DateOnly start,
            DateOnly end,
            decimal value,
            string accession
        ) =>
            new()
            {
                EquityIssuerId = stock.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = start,
                PeriodEnd = end,
                Value = value,
                FiscalYear = 2025,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = new DateOnly(2026, 2, 1),
                AccessionNumber = accession,
            };

        DbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(
                    preferred,
                    new DateOnly(2003, 5, 13),
                    new DateOnly(2025, 12, 31),
                    9_999m,
                    "overlong-preferred"
                ),
                Fact(
                    variant,
                    new DateOnly(2025, 1, 1),
                    new DateOnly(2025, 12, 30),
                    200m,
                    "valid-variant"
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetFinancialStatement("AAPL", statement: "income", year: 2025, period: "FY");

        result.Should().Contain("$200");
        result.Should().NotContain("$9,999");
    }
}
