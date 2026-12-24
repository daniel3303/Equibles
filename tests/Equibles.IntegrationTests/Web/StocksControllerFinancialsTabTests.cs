using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Finra.Data;
using Equibles.Finra.Repositories;
using Equibles.Holdings.Data;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Prices.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Web.Controllers;
using Equibles.Web.Services;
using Equibles.Web.ViewModels.Stocks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// Pins the Financials tab (#946). An existing ticker must resolve via
/// <c>LoadStock(ticker.ToUpper())</c>, render the shared "Show" view with
/// <c>ActiveTab == "financials"</c>, and stash a populated
/// <see cref="FinancialsTabViewModel"/> whose rows follow the curated
/// <see cref="Equibles.Sec.FinancialFacts.Data.Statements.FinancialStatementConcepts"/>
/// order. Two filings of the same concept are seeded to assert the latest-filed
/// (restated) value is the one surfaced — the contract the tab shares with the
/// MCP tool (#875).
/// </summary>
public class StocksControllerFinancialsTabTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;

    public StocksControllerFinancialsTabTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new MediaModuleConfiguration(),
            new SecTestModuleConfiguration(),
            new FinancialFactsModuleConfiguration(),
            new HoldingsModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new FinraModuleConfiguration(),
            new InsiderTradingModuleConfiguration(),
            new CongressModuleConfiguration(),
            new PricesModuleConfiguration()
        );
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task Financials_ExistingTickerWithFacts_ReturnsShowViewWithLatestFiledIncomeStatement()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var revenueConcept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        _dbContext.Set<EquityIssuer>().Add(stock);
        _dbContext.Set<FinancialConcept>().Add(revenueConcept);
        // Same concept/period reported twice; the restatement (later FiledDate)
        // carries 400 and must win over the original 383.
        _dbContext
            .Set<FinancialFact>()
            .AddRange(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = revenueConcept.Id,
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
                    FinancialConceptId = revenueConcept.Id,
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
        await _dbContext.SaveChangesAsync();

        var stockTabService = new StockTabService(
            new InstitutionalHoldingRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new DailyShortVolumeRepository(_dbContext),
            new ShortInterestRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new Form144FilingRepository(_dbContext),
            new FormDFilingRepository(_dbContext),
            new NCenFilingRepository(_dbContext),
            new NportFilingRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new FinancialFactRepository(_dbContext),
            new FinancialConceptRepository(_dbContext),
            new EquityIssuerRepository(_dbContext)
        );
        var controller = new StocksController(
            new EquityIssuerRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new InstitutionalHoldingRepository(_dbContext),
            new DocumentRepository(_dbContext),
            stockTabService,
            Substitute.For<IFileManager>(),
            Substitute.For<ILogger<StocksController>>()
        )
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        // Lowercase ticker exercises LoadStock's ToUpper() normalisation.
        var result = await controller.Financials(
            "aapl",
            FinancialStatementType.IncomeStatement,
            year: null,
            period: null
        );

        var view = result.Should().BeOfType<ViewResult>().Subject;
        view.ViewName.Should().Be("Show");
        view.Model.Should()
            .BeOfType<StockDetailViewModel>()
            .Which.ActiveTab.Should()
            .Be("financials");

        var tab = controller
            .ViewData["TabViewModel"]
            .Should()
            .BeOfType<FinancialsTabViewModel>()
            .Subject;
        tab.HasData.Should().BeTrue();
        tab.SelectedYear.Should().Be(2023);
        tab.SelectedPeriod.Should().Be(SecFiscalPeriod.FullYear);
        tab.AvailablePeriods.Should().ContainSingle();

        var revenueLine = tab.Lines.Should().Contain(l => l.Label == "Revenue").Subject;
        revenueLine.HasValue.Should().BeTrue();
        revenueLine.Value.Should().Be(400_000_000_000m, "the latest-filed restatement wins");
        revenueLine.Unit.Should().Be("USD");

        // A curated concept the company NEVER reported is hidden entirely — the
        // catalog spans 71 cross-sector lines, and rendering them all would
        // drown a software company's statement in bank/insurer dashes.
        tab.Lines.Should().NotContain(l => l.Label == "Net Income");
    }

    [Fact]
    public async Task Financials_MultiplePeriods_OrdersChronologicallyAndDefaultsToLatestAnnual()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        _dbContext.Set<EquityIssuer>().Add(stock);
        _dbContext.Set<FinancialConcept>().Add(concept);

        FinancialFact Fact(int fy, SecFiscalPeriod fp, string accn) =>
            new()
            {
                Id = Guid.NewGuid(),
                EquityIssuerId = stock.Id,
                FinancialConceptId = concept.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(fy, 1, 1),
                PeriodEnd = new DateOnly(fy, 12, 31),
                Value = 1m,
                FiscalYear = fy,
                FiscalPeriod = fp,
                Form = DocumentType.TenK,
                FiledDate = new DateOnly(fy + 1, 2, 1),
                AccessionNumber = accn,
            };

        // Seed deliberately out of order, mixing an annual and a quarter in the
        // same year, to exercise the chronological-rank ordering (enum ordinal
        // would float FY to the wrong end).
        _dbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(2022, SecFiscalPeriod.FullYear, "a-2022-fy"),
                Fact(2023, SecFiscalPeriod.Q1, "a-2023-q1"),
                Fact(2023, SecFiscalPeriod.FullYear, "a-2023-fy")
            );
        await _dbContext.SaveChangesAsync();

        var stockTabService = new StockTabService(
            new InstitutionalHoldingRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new DailyShortVolumeRepository(_dbContext),
            new ShortInterestRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new Form144FilingRepository(_dbContext),
            new FormDFilingRepository(_dbContext),
            new NCenFilingRepository(_dbContext),
            new NportFilingRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new FinancialFactRepository(_dbContext),
            new FinancialConceptRepository(_dbContext),
            new EquityIssuerRepository(_dbContext)
        );

        var tab = await stockTabService.LoadFinancialsTab(
            stock,
            FinancialStatementType.IncomeStatement,
            year: null,
            period: null
        );

        tab.AvailablePeriods.Select(p => p.Token)
            .Should()
            .ContainInOrder("2023-FullYear", "2023-Q1", "2022-FullYear");
        // Default selection is the first option — the latest year's annual.
        tab.SelectedYear.Should().Be(2023);
        tab.SelectedPeriod.Should().Be(SecFiscalPeriod.FullYear);
    }

    [Fact]
    public async Task Financials_DimensionalSegmentFactForSameConcept_ExcludedSoConsolidatedTotalWins()
    {
        // The XBRL extractor persists dimensional (segment/geography/product) facts
        // that share a concept, period and accession with their consolidated
        // sibling, discriminated only by a non-empty DimensionsKey. The statement
        // must render the consolidated total, never a segment. Here the dimensional
        // row (iPhone revenue, 39bn) is filed LATER than the consolidated total
        // (400bn): a per-concept "latest filed" collapse that forgot to exclude
        // dimensional rows would surface 39bn, so this pins that they are filtered
        // out at the query (GetConsolidatedByStock), not merely out-sorted.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var revenueConcept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        _dbContext.Set<EquityIssuer>().Add(stock);
        _dbContext.Set<FinancialConcept>().Add(revenueConcept);

        FinancialFact Revenue(decimal value, DateOnly filed, string accn, string dimensionsKey) =>
            new()
            {
                Id = Guid.NewGuid(),
                EquityIssuerId = stock.Id,
                FinancialConceptId = revenueConcept.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2023, 1, 1),
                PeriodEnd = new DateOnly(2023, 12, 31),
                Value = value,
                FiscalYear = 2023,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = filed,
                AccessionNumber = accn,
                DimensionsKey = dimensionsKey,
            };

        _dbContext
            .Set<FinancialFact>()
            .AddRange(
                // Consolidated total — empty DimensionsKey, the only context the
                // Company Facts API reports.
                Revenue(400_000_000_000m, new DateOnly(2024, 1, 15), "0000320193-24-000001", ""),
                // iPhone segment cut — non-empty DimensionsKey, filed later so it
                // would win a naive latest-filed pick.
                Revenue(
                    39_000_000_000m,
                    new DateOnly(2024, 6, 1),
                    "0000320193-24-000001",
                    "e3b0c44298fc1c149afbf4c8996fb924"
                )
            );
        await _dbContext.SaveChangesAsync();

        var stockTabService = new StockTabService(
            new InstitutionalHoldingRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new DailyShortVolumeRepository(_dbContext),
            new ShortInterestRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new Form144FilingRepository(_dbContext),
            new FormDFilingRepository(_dbContext),
            new NCenFilingRepository(_dbContext),
            new NportFilingRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new FinancialFactRepository(_dbContext),
            new FinancialConceptRepository(_dbContext),
            new EquityIssuerRepository(_dbContext)
        );

        var tab = await stockTabService.LoadFinancialsTab(
            stock,
            FinancialStatementType.IncomeStatement,
            year: null,
            period: null
        );

        var revenueLine = tab.Lines.Should().Contain(l => l.Label == "Revenue").Subject;
        revenueLine.HasValue.Should().BeTrue();
        revenueLine
            .Value.Should()
            .Be(
                400_000_000_000m,
                "the consolidated total wins; the later-filed segment cut is excluded"
            );
        // The dimensional row shares the period, so it must not add a phantom option.
        tab.AvailablePeriods.Should().ContainSingle();
    }

    [Fact]
    public async Task Financials_OverlongLatestStampDoesNotBecomeTheDefaultPeriod()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "NTAP",
            Name: "NetApp, Inc.",
            Cik: "0001002047"
        );
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenue",
        };
        _dbContext.Set<EquityIssuer>().Add(stock);
        _dbContext.Set<FinancialConcept>().Add(revenue);

        FinancialFact Fact(
            int fiscalYear,
            DateOnly start,
            DateOnly end,
            decimal value,
            string accession
        ) =>
            new()
            {
                EquityIssuerId = stock.Id,
                FinancialConceptId = revenue.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = start,
                PeriodEnd = end,
                Value = value,
                FiscalYear = fiscalYear,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = end.AddDays(30),
                AccessionNumber = accession,
            };

        _dbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(
                    2024,
                    new DateOnly(2024, 1, 1),
                    new DateOnly(2024, 12, 31),
                    120m,
                    "valid-fy24"
                ),
                Fact(
                    2025,
                    new DateOnly(2003, 5, 13),
                    new DateOnly(2025, 1, 24),
                    9_999m,
                    "overlong-fy25"
                )
            );
        await _dbContext.SaveChangesAsync();

        var stockTabService = new StockTabService(
            new InstitutionalHoldingRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new DailyShortVolumeRepository(_dbContext),
            new ShortInterestRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new Form144FilingRepository(_dbContext),
            new FormDFilingRepository(_dbContext),
            new NCenFilingRepository(_dbContext),
            new NportFilingRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new FinancialFactRepository(_dbContext),
            new FinancialConceptRepository(_dbContext),
            new EquityIssuerRepository(_dbContext)
        );

        var tab = await stockTabService.LoadFinancialsTab(
            stock,
            FinancialStatementType.IncomeStatement,
            year: null,
            period: null
        );

        tab.AvailablePeriods.Should().ContainSingle(p => p.FiscalYear == 2024);
        tab.SelectedYear.Should().Be(2024);
        tab.Lines.Should().ContainSingle(l => l.Label == "Revenue" && l.Value == 120m);
    }

    // Microsoft's FY2026 10-K tags no depreciation and amortization total, only depreciation 34,300
    // and amortization of intangible assets 4,700 (millions): the cash flow line is their sum, marked
    // as a sum and never as a derived quarter.
    [Fact]
    public async Task Financials_DepreciationWithoutATotal_LineIsASumNotADerivedQuarter()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "MSFT",
            Name: "Microsoft Corporation",
            Cik: "0000789019"
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        foreach (
            var (tag, millions) in new[]
            {
                ("Depreciation", 34_300m),
                ("AmortizationOfIntangibleAssets", 4_700m),
                ("NetCashProvidedByUsedInOperatingActivities", 182_935m),
            }
        )
        {
            var concept = new FinancialConcept
            {
                Id = Guid.NewGuid(),
                Taxonomy = FactTaxonomy.UsGaap,
                Tag = tag,
                Label = tag,
            };
            _dbContext.Set<FinancialConcept>().Add(concept);
            _dbContext
                .Set<FinancialFact>()
                .Add(
                    new FinancialFact
                    {
                        EquityIssuerId = stock.Id,
                        FinancialConceptId = concept.Id,
                        Unit = "USD",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = new DateOnly(2025, 7, 1),
                        PeriodEnd = new DateOnly(2026, 6, 30),
                        Value = millions * 1_000_000m,
                        FiscalYear = 2026,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Form = DocumentType.TenK,
                        FiledDate = new DateOnly(2026, 7, 29),
                        AccessionNumber = "0001193125-26-323660",
                    }
                );
        }
        await _dbContext.SaveChangesAsync();

        var stockTabService = new StockTabService(
            new InstitutionalHoldingRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new DailyShortVolumeRepository(_dbContext),
            new ShortInterestRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new Form144FilingRepository(_dbContext),
            new FormDFilingRepository(_dbContext),
            new NCenFilingRepository(_dbContext),
            new NportFilingRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new FinancialFactRepository(_dbContext),
            new FinancialConceptRepository(_dbContext),
            new EquityIssuerRepository(_dbContext)
        );

        var tab = await stockTabService.LoadFinancialsTab(
            stock,
            FinancialStatementType.CashFlow,
            year: 2026,
            period: SecFiscalPeriod.FullYear
        );

        var line = tab.Lines.Single(l => l.HasValue && l.Value == 39_000_000_000m);
        line.Summed.Should().BeTrue();
        line.Derived.Should().BeFalse();
        tab.Lines.Where(l => l != line).Should().OnlyContain(l => !l.Summed);
    }

    [Fact]
    public async Task Financials_OwnersProfitTaggedWithTheOppositeSign_NetIncomeReadsTheProvenSign()
    {
        // PicPay's 2025 20-F tags its profit as a loss: total profit equals the owners' figure plus
        // the minority share only once the owners' figure is negated.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "PICS",
            Name: "PicPay Holdings",
            Cik: "0002048566"
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        foreach (
            var (tag, value) in new[]
            {
                ("ProfitLossAttributableToOwnersOfParent", -1_091_487_000m),
                ("ProfitLoss", 1_141_606_000m),
                ("ProfitLossAttributableToNoncontrollingInterests", 50_119_000m),
            }
        )
        {
            var concept = new FinancialConcept
            {
                Id = Guid.NewGuid(),
                Taxonomy = FactTaxonomy.IfrsFull,
                Tag = tag,
                Label = tag,
            };
            _dbContext.Set<FinancialConcept>().Add(concept);
            _dbContext
                .Set<FinancialFact>()
                .Add(
                    new FinancialFact
                    {
                        EquityIssuerId = stock.Id,
                        FinancialConceptId = concept.Id,
                        Unit = "BRL",
                        PeriodType = FactPeriodType.Duration,
                        PeriodStart = new DateOnly(2025, 1, 1),
                        PeriodEnd = new DateOnly(2025, 12, 31),
                        Value = value,
                        FiscalYear = 2025,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        Form = DocumentType.TwentyF,
                        FiledDate = new DateOnly(2026, 4, 30),
                        AccessionNumber = "0001213900-26-049950",
                        DimensionsKey = "",
                    }
                );
        }
        await _dbContext.SaveChangesAsync();

        var stockTabService = new StockTabService(
            new InstitutionalHoldingRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new DailyShortVolumeRepository(_dbContext),
            new ShortInterestRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new Form144FilingRepository(_dbContext),
            new FormDFilingRepository(_dbContext),
            new NCenFilingRepository(_dbContext),
            new NportFilingRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new FinancialFactRepository(_dbContext),
            new FinancialConceptRepository(_dbContext),
            new EquityIssuerRepository(_dbContext)
        );

        var tab = await stockTabService.LoadFinancialsTab(
            stock,
            FinancialStatementType.IncomeStatement,
            year: 2025,
            period: SecFiscalPeriod.FullYear
        );

        tab.Lines.Single(l => l.Label == "Net Income").Value.Should().Be(1_091_487_000m);
    }

    private StockTabService StockTabWithAnchors() =>
        new(
            new InstitutionalHoldingRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new DailyShortVolumeRepository(_dbContext),
            new ShortInterestRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new Form144FilingRepository(_dbContext),
            new FormDFilingRepository(_dbContext),
            new NCenFilingRepository(_dbContext),
            new NportFilingRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new FinancialFactRepository(_dbContext),
            new FinancialConceptRepository(_dbContext),
            new EquityIssuerRepository(_dbContext),
            financialConceptAnchorRepository: new FinancialConceptAnchorRepository(_dbContext)
        );

    private FinancialConcept IfrsConcept(string tag, FactTaxonomy taxonomy = FactTaxonomy.IfrsFull)
    {
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = taxonomy,
            Tag = tag,
            Label = tag,
        };
        _dbContext.Set<FinancialConcept>().Add(concept);
        return concept;
    }

    private Document AnnualReport(EquityIssuer issuer, string accession, DateOnly filed)
    {
        var report = new Document
        {
            Issuer = issuer,
            Content = new Equibles.Media.Data.Models.File
            {
                Name = "primary-doc",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = [0x20] },
            },
            DocumentType = DocumentType.EsefAnnualReport,
            ReportingDate = filed,
            ReportingForDate = new DateOnly(2025, 12, 31),
            AccessionNumber = accession,
        };
        _dbContext.Add(report);
        return report;
    }

    private void AddFact(
        Document report,
        FinancialConcept concept,
        decimal millions,
        bool balance = false
    ) =>
        _dbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    EquityIssuerId = report.Issuer.Id,
                    FinancialConceptId = concept.Id,
                    Document = report,
                    Unit = "EUR",
                    PeriodType = balance ? FactPeriodType.Instant : FactPeriodType.Duration,
                    PeriodStart = balance ? new DateOnly(2025, 12, 31) : new DateOnly(2025, 1, 1),
                    PeriodEnd = new DateOnly(2025, 12, 31),
                    Value = millions * 1_000_000m,
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.EsefAnnualReport,
                    FiledDate = report.ReportingDate,
                    AccessionNumber = report.AccessionNumber,
                    DimensionsKey = "",
                }
            );

    // Legrand's FY2025 report states depreciation and amortization only in four lines of its own under the IFRS
    // add-back that includes impairment (146.6, 145.3, 23.7 and 93.5 million euros): the cash flow line is their sum,
    // marked as a sum that includes impairment.
    [Fact]
    public async Task Financials_DepreciationOnlyInTheFilersOwnLines_LineIsASumWithImpairment()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "LR",
            Name: "Legrand",
            LegalEntityIdentifier: "969500XXRPGD7HCAFA90"
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        IfrsConcept("DepreciationAndAmortisationExpense");
        var withImpairment = IfrsConcept(ReportedDepreciationParts.WithImpairmentTag);
        var report = AnnualReport(
            stock,
            "969500XXRPGD7HCAFA90-20251231-FR",
            new DateOnly(2026, 4, 9)
        );
        foreach (
            var (tag, millions) in new[]
            {
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfTangibleAssets", 146.6m),
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfIntangibleAssets", 145.3m),
                (
                    "legrand:AdjustmentsForDepreciationAndAmortisationOfCapitalizedDevelopmentCosts",
                    23.7m
                ),
                ("legrand:AdjustmentsForDepreciationAndAmortisationOfRightOfUseAssets", 93.5m),
            }
        )
        {
            var own = IfrsConcept(tag, FactTaxonomy.Custom);
            AddFact(report, own, millions);
            _dbContext.Add(
                new FinancialConceptAnchor
                {
                    Document = report,
                    FinancialConceptId = own.Id,
                    IfrsConceptId = withImpairment.Id,
                    IfrsIsWider = true,
                }
            );
        }
        AddFact(report, IfrsConcept("CashFlowsFromUsedInOperatingActivities"), 1_900m);
        await _dbContext.SaveChangesAsync();

        var tab = await StockTabWithAnchors()
            .LoadFinancialsTab(
                stock,
                FinancialStatementType.CashFlow,
                year: 2025,
                period: SecFiscalPeriod.FullYear
            );

        var line = tab.Lines.Single(l => l.HasValue && l.Value == 409_100_000m);
        line.Summed.Should().BeTrue();
        line.WithImpairment.Should().BeTrue();
        line.Derived.Should().BeFalse();
    }

    // Wolters Kluwer's 31 December 2025 balance sheet states short-term debt only as current bonds (500 million euros)
    // and other current borrowings (221), beside current lease liabilities (57), in a report stored twice: the line
    // reads one 721 marked as a sum of borrowings. Only the copy filed last stores anchors, none of them a borrowing.
    [Fact]
    public async Task Financials_ShortTermDebtOnlyByType_LineIsTheSumOfBorrowings()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "WKL",
            Name: "Wolters Kluwer",
            LegalEntityIdentifier: "724500TEM53I0U077B74"
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        IfrsConcept("CurrentBorrowings");
        var bonds = IfrsConcept("CurrentBondsIssuedAndCurrentPortionOfNoncurrentBondsIssued");
        var otherBorrowings = IfrsConcept(
            "OtherCurrentBorrowingsAndCurrentPortionOfOtherNoncurrentBorrowings"
        );
        var leases = IfrsConcept("CurrentLeaseLiabilities");
        var currentLiabilities = IfrsConcept("CurrentLiabilities");
        var deferredIncome = IfrsConcept(
            "CurrentDeferredIncomeIncludingCurrentContractLiabilities"
        );
        var anchored = AnnualReport(
            stock,
            "724500TEM53I0U077B74-20251231-NL",
            new DateOnly(2026, 3, 18)
        );
        foreach (
            var report in new[]
            {
                anchored,
                AnnualReport(stock, "3c945d776ac6491287379edb8f3c7c6d", new DateOnly(2026, 3, 11)),
            }
        )
        {
            AddFact(report, bonds, 500m, balance: true);
            AddFact(report, otherBorrowings, 221m, balance: true);
            AddFact(report, leases, 57m, balance: true);
            AddFact(report, currentLiabilities, 4_058m, balance: true);
        }
        var ownDeferredIncome = IfrsConcept(
            "wolt:wklDeferredIncomeClassifiedAsCurrent",
            FactTaxonomy.Custom
        );
        AddFact(anchored, ownDeferredIncome, 1_911m, balance: true);
        _dbContext.Add(
            new FinancialConceptAnchor
            {
                Document = anchored,
                FinancialConceptId = ownDeferredIncome.Id,
                IfrsConceptId = deferredIncome.Id,
                IfrsIsWider = true,
            }
        );
        await _dbContext.SaveChangesAsync();

        var tab = await StockTabWithAnchors()
            .LoadFinancialsTab(
                stock,
                FinancialStatementType.BalanceSheet,
                year: 2025,
                period: SecFiscalPeriod.FullYear
            );

        var line = tab.Lines.Single(l => l.Label == "Short-Term Debt");
        line.Value.Should().Be(721_000_000m);
        line.StandIn.Should().BeSameAs(AnchoredStandIns.ShortTermDebt);
    }

    // The filed 2017 quarter repeats the half-year (334.0 million). The next year's report states that half-year alone,
    // under its own fiscal year, so the tab shows the half-year less the first quarter.
    [Fact]
    public async Task Financials_SecondQuarterProvedByTheNextYearsReport_IsShown()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "NEXT",
            Name: "Next Year Company"
        );
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "NetCashProvidedByUsedInOperatingActivities",
            Label = "Operating cash flow",
        };
        _dbContext.Add(stock);
        _dbContext.Add(concept);
        void Add(
            string start,
            string end,
            SecFiscalPeriod period,
            int stamp,
            string filed,
            decimal value
        ) =>
            _dbContext.Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = DateOnly.Parse(start),
                    PeriodEnd = DateOnly.Parse(end),
                    Value = value,
                    FiscalYear = stamp,
                    FiscalPeriod = period,
                    Form = DocumentType.TenQ,
                    FiledDate = DateOnly.Parse(filed),
                    AccessionNumber = filed,
                }
            );
        Add("2017-01-01", "2017-03-30", SecFiscalPeriod.Q1, 2017, "2017-05-05", 111_700_000m);
        Add("2017-01-01", "2017-06-29", SecFiscalPeriod.Q2, 2017, "2017-08-04", 334_000_000m);
        Add("2017-03-31", "2017-06-29", SecFiscalPeriod.Q2, 2017, "2017-08-04", 334_000_000m);
        Add("2017-01-01", "2017-03-30", SecFiscalPeriod.Q1, 2018, "2018-05-03", 111_700_000m);
        Add("2017-01-01", "2017-06-29", SecFiscalPeriod.Q2, 2018, "2018-08-01", 334_000_000m);
        await _dbContext.SaveChangesAsync();

        var tab = await StockTabWithAnchors()
            .LoadFinancialsTab(
                stock,
                FinancialStatementType.CashFlow,
                year: 2017,
                period: SecFiscalPeriod.Q2
            );

        tab.Lines.Where(line => line.HasValue)
            .Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(222_300_000m);
    }
}
