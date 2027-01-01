using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data;
using Equibles.Congress.Data.Models;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Finra.Data;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data;
using Equibles.Media.Data.Models;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Equibles.Web.Services;
using Equibles.Web.ViewModels.Stocks;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Web;

public class StockTabServiceTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly StockTabService _service;

    public StockTabServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new MediaModuleConfiguration(),
            new SecTestModuleConfiguration(),
            new FinancialFactsModuleConfiguration(),
            new FinraModuleConfiguration(),
            new HoldingsModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new InsiderTradingModuleConfiguration(),
            new CongressModuleConfiguration(),
            new PricesModuleConfiguration()
        );

        _service = new StockTabService(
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
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    [Fact]
    public async Task LoadFinancialsTab_ReadsTheFiledNetQuarterBesideABeforeInterestYear()
    {
        var issuer = CreateStock();
        var rows = RecordedBankQuarters.Read(
            """
            0000000001-22-000001 10-Q 2022-05-09 2022-01-01 2022-03-31 2022 Q1 NII=31355 NONII=9218 GROSS=33499 IE=2144 AFTER=29463 PROV2=1892 COST=24137 FEE2=2877
            0000000001-23-000001 10-Q 2023-05-09 2022-01-01 2022-03-31 2022 Q1 NII=31355 NONII=8135 GROSS=33499 IE=2144 AFTER=28638 PROV2=2717 COST=22229 FEE2=1794
            0000000001-25-000001 10-K 2025-02-28 2022-01-01 2022-12-31 2022 FY NII=141407 NONII=27281 GROSS=157540 IEO=16133 AFTER=133765 PROV2=7642 COST=92970 REV=184821
            """
        );
        var concepts = rows.Select(row => row.Tag)
            .Distinct()
            .ToDictionary(
                tag => tag,
                tag => new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                }
            );
        foreach (var (tag, fact) in rows)
        {
            fact.EquityIssuerId = issuer.Id;
            fact.FinancialConcept = concepts[tag];
            _dbContext.Add(fact);
        }
        await _dbContext.SaveChangesAsync();

        var quarter = await _service.LoadFinancialsTab(
            issuer,
            FinancialStatementType.IncomeStatement,
            2022,
            SecFiscalPeriod.Q1
        );
        var revenue = quarter.Lines.Should().ContainSingle(line => line.Label == "Revenue").Which;
        revenue.HasValue.Should().BeTrue();
        revenue.Value.Should().Be(39_490_000m);
        revenue.FiledDate.Should().Be(new DateOnly(2023, 5, 9));
        revenue.Unit.Should().Be("USD");
        revenue.Derived.Should().BeFalse();
        var annual = await _service.LoadFinancialsTab(
            issuer,
            FinancialStatementType.IncomeStatement,
            2022,
            SecFiscalPeriod.FullYear
        );
        annual
            .Lines.Should()
            .ContainSingle(line => line.Label == "Revenue")
            .Which.Value.Should()
            .Be(184_821_000m);
    }

    [Theory]
    [InlineData(false, 20_000_000)]
    [InlineData(true, 17_284_000)]
    public async Task LoadFinancialsTab_UsesTheIssuersFiscalYearSourceForBankRevenue(
        bool yearsFromReports,
        int expectedRevenue
    )
    {
        var issuer = CreateStock();
        issuer.FiscalYearEndMonth = 12;
        issuer.FiscalYearEndDay = 31;
        if (yearsFromReports)
            issuer.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
        var rows = RecordedBankQuarters.Read(
            RecordedBankQuarters.SplitFourthQuarterBesideNextYearsTotal
        );
        var concepts = rows.Select(row => row.Tag)
            .Distinct()
            .ToDictionary(
                tag => tag,
                tag => new FinancialConcept
                {
                    Taxonomy = FactTaxonomy.UsGaap,
                    Tag = tag,
                    Label = tag,
                }
            );
        foreach (var (tag, fact) in rows)
        {
            fact.EquityIssuerId = issuer.Id;
            fact.FinancialConcept = concepts[tag];
            _dbContext.Add(fact);
        }
        await _dbContext.SaveChangesAsync();

        var quarter = await _service.LoadFinancialsTab(
            issuer,
            FinancialStatementType.IncomeStatement,
            2011,
            SecFiscalPeriod.Q4
        );

        quarter
            .Lines.Should()
            .ContainSingle(line => line.Label == "Revenue")
            .Which.Value.Should()
            .Be(expectedRevenue);
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private EquityIssuer CreateStock(
        string ticker = "AAPL",
        string name = "Apple Inc.",
        string cik = null
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: name,
            Cik: cik ?? Guid.NewGuid().ToString()[..10]
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        return stock;
    }

    private File CreateFile()
    {
        return new File
        {
            Id = Guid.NewGuid(),
            Name = "filing",
            Extension = "html",
            ContentType = "text/html",
            Size = 1024,
            FileContent = new FileContent { Bytes = [0x01] },
        };
    }

    private InsiderOwner CreateInsiderOwner(string name = "John Doe", string ownerCik = null)
    {
        var owner = new InsiderOwner
        {
            Id = Guid.NewGuid(),
            Name = name,
            OwnerCik = ownerCik ?? Guid.NewGuid().ToString()[..10],
        };
        _dbContext.Set<InsiderOwner>().Add(owner);
        return owner;
    }

    private CongressMember CreateCongressMember(string name = "Jane Smith")
    {
        var member = new CongressMember
        {
            Id = Guid.NewGuid(),
            Name = name,
            Position = CongressPosition.Senator,
        };
        _dbContext.Set<CongressMember>().Add(member);
        return member;
    }

    private InstitutionalHolder CreateInstitutionalHolder(
        string name = "Vanguard",
        string cik = null
    )
    {
        var holder = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Name = name,
            Cik = cik ?? Guid.NewGuid().ToString()[..10],
        };
        _dbContext.Set<InstitutionalHolder>().Add(holder);
        return holder;
    }

    // ── LoadShortVolumeTab ──────────────────────────────────────────────

    [Fact]
    public async Task LoadShortVolumeTab_WithVolumes_ReturnsDataOrderedByDateAscending()
    {
        EquityIssuer stock = CreateStock();
        _dbContext
            .Set<DailyShortVolume>()
            .AddRange(
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    Date = new DateOnly(2025, 3, 10),
                    ShortVolume = 500_000,
                    ShortExemptVolume = 1_000,
                    TotalVolume = 1_200_000,
                    Market = "NYSE",
                },
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    Date = new DateOnly(2025, 3, 11),
                    ShortVolume = 600_000,
                    ShortExemptVolume = 1_500,
                    TotalVolume = 1_300_000,
                    Market = "NYSE",
                },
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    Date = new DateOnly(2025, 3, 12),
                    ShortVolume = 550_000,
                    ShortExemptVolume = 1_200,
                    TotalVolume = 1_250_000,
                    Market = "NYSE",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadShortVolumeTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.ShortVolumes.Should().HaveCount(3);
        result.ShortVolumes.First().Date.Should().Be(new DateOnly(2025, 3, 10));
        result.ShortVolumes.Last().Date.Should().Be(new DateOnly(2025, 3, 12));
    }

    [Fact]
    public async Task LoadShortVolumeTab_NoVolumes_ReturnsEmptyList()
    {
        EquityIssuer stock = CreateStock();
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadShortVolumeTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.ShortVolumes.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadShortVolumeTab_MoreThan90Records_ReturnsOnly90MostRecent()
    {
        EquityIssuer stock = CreateStock();
        for (var i = 0; i < 100; i++)
        {
            _dbContext
                .Set<DailyShortVolume>()
                .Add(
                    new DailyShortVolume
                    {
                        EquityListingId = Equibles
                            .TestSupport.NativeListingSeed.ForStock(
                                _dbContext,
                                stock,
                                stock.Presentation.Listing.Ticker
                            )
                            .Id,
                        ListedTicker = stock.Presentation.Listing.Ticker,
                        Date = new DateOnly(2025, 1, 1).AddDays(i),
                        ShortVolume = 100_000 + i,
                        ShortExemptVolume = 100,
                        TotalVolume = 500_000,
                        Market = "NYSE",
                    }
                );
        }
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadShortVolumeTab(stock);

        result.ShortVolumes.Should().HaveCount(90);
        // Should contain only the 90 most recent, ordered ascending
        result.ShortVolumes.First().Date.Should().Be(new DateOnly(2025, 1, 1).AddDays(10));
        result.ShortVolumes.Last().Date.Should().Be(new DateOnly(2025, 1, 1).AddDays(99));
    }

    [Fact]
    public async Task LoadShortVolumeTab_DoesNotReturnOtherStocksData()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc.");
        EquityIssuer msft = CreateStock("MSFT", "Microsoft Corp.", "0000789019");
        _dbContext
            .Set<DailyShortVolume>()
            .AddRange(
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            apple,
                            apple.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = apple.Presentation.Listing.Ticker,
                    Date = new DateOnly(2025, 3, 10),
                    ShortVolume = 500_000,
                    TotalVolume = 1_200_000,
                    Market = "NYSE",
                },
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            msft,
                            msft.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = msft.Presentation.Listing.Ticker,
                    Date = new DateOnly(2025, 3, 10),
                    ShortVolume = 300_000,
                    TotalVolume = 900_000,
                    Market = "NASDAQ",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadShortVolumeTab(apple);

        result.ShortVolumes.Should().HaveCount(1);
        result.ShortVolumes.Single().ShortVolume.Should().Be(500_000);
    }

    // ── LoadShortInterestTab ────────────────────────────────────────────

    [Fact]
    public async Task LoadShortInterestTab_WithData_ReturnsOrderedBySettlementDateAscending()
    {
        EquityIssuer stock = CreateStock();
        _dbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2025, 1, 15),
                    CurrentShortPosition = 10_000_000,
                    PreviousShortPosition = 9_500_000,
                    ChangeInShortPosition = 500_000,
                    AverageDailyVolume = 50_000_000,
                    DaysToCover = 0.2m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2025, 1, 31),
                    CurrentShortPosition = 10_500_000,
                    PreviousShortPosition = 10_000_000,
                    ChangeInShortPosition = 500_000,
                    AverageDailyVolume = 48_000_000,
                    DaysToCover = 0.22m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2025, 2, 14),
                    CurrentShortPosition = 11_000_000,
                    PreviousShortPosition = 10_500_000,
                    ChangeInShortPosition = 500_000,
                    AverageDailyVolume = 52_000_000,
                    DaysToCover = 0.21m,
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadShortInterestTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.ShortInterests.Should().HaveCount(3);
        result.ShortInterests.First().SettlementDate.Should().Be(new DateOnly(2025, 1, 15));
        result.ShortInterests.Last().SettlementDate.Should().Be(new DateOnly(2025, 2, 14));
    }

    [Fact]
    public async Task LoadShortInterestTab_NoData_ReturnsEmptyList()
    {
        EquityIssuer stock = CreateStock();
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadShortInterestTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.ShortInterests.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadShortInterestTab_MoreThan24Records_ReturnsOnly24MostRecent()
    {
        EquityIssuer stock = CreateStock();
        for (var i = 0; i < 30; i++)
        {
            _dbContext
                .Set<ShortInterest>()
                .Add(
                    new ShortInterest
                    {
                        EquityListingId = Equibles
                            .TestSupport.NativeListingSeed.ForStock(
                                _dbContext,
                                stock,
                                stock.Presentation.Listing.Ticker
                            )
                            .Id,
                        ListedTicker = stock.Presentation.Listing.Ticker,
                        SettlementDate = new DateOnly(2024, 1, 15).AddDays(i * 15),
                        CurrentShortPosition = 10_000_000 + i * 100_000,
                        PreviousShortPosition = 10_000_000 + (i - 1) * 100_000,
                        ChangeInShortPosition = 100_000,
                    }
                );
        }
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadShortInterestTab(stock);

        result.ShortInterests.Should().HaveCount(24);
    }

    // ── LoadFtdTab ──────────────────────────────────────────────────────

    [Fact]
    public async Task LoadFtdTab_WithData_ReturnsOrderedBySettlementDateAscending()
    {
        EquityIssuer stock = CreateStock();
        _dbContext
            .Set<FailToDeliver>()
            .AddRange(
                new FailToDeliver
                {
                    EquityListingId = NativeListingSeed.ForStock(_dbContext, stock).Id,

                    ListedTicker = stock.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2025, 1, 2),
                    Quantity = 50_000,
                    Price = 150.25m,
                },
                new FailToDeliver
                {
                    EquityListingId = NativeListingSeed.ForStock(_dbContext, stock).Id,

                    ListedTicker = stock.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2025, 1, 3),
                    Quantity = 30_000,
                    Price = 151.50m,
                },
                new FailToDeliver
                {
                    EquityListingId = NativeListingSeed.ForStock(_dbContext, stock).Id,

                    ListedTicker = stock.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2025, 1, 6),
                    Quantity = 45_000,
                    Price = 149.75m,
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadFtdTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.FailsToDeliver.Should().HaveCount(3);
        result.FailsToDeliver.First().SettlementDate.Should().Be(new DateOnly(2025, 1, 2));
        result.FailsToDeliver.Last().SettlementDate.Should().Be(new DateOnly(2025, 1, 6));
    }

    [Fact]
    public async Task LoadFtdTab_NoData_ReturnsEmptyList()
    {
        EquityIssuer stock = CreateStock();
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadFtdTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.FailsToDeliver.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadFtdTab_MoreThan90Records_ReturnsOnly90MostRecent()
    {
        EquityIssuer stock = CreateStock();
        for (var i = 0; i < 100; i++)
        {
            _dbContext
                .Set<FailToDeliver>()
                .Add(
                    new FailToDeliver
                    {
                        EquityListingId = NativeListingSeed.ForStock(_dbContext, stock).Id,

                        ListedTicker = stock.Presentation.Listing.Ticker,
                        SettlementDate = new DateOnly(2025, 1, 1).AddDays(i),
                        Quantity = 10_000 + i,
                        Price = 150m,
                    }
                );
        }
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadFtdTab(stock);

        result.FailsToDeliver.Should().HaveCount(90);
    }

    // ── LoadDocumentsTab ────────────────────────────────────────────────

    [Fact]
    public async Task LoadDocumentsTab_WithDocuments_ReturnsDocumentsOrderedByReportingDateDescending()
    {
        EquityIssuer stock = CreateStock();
        _dbContext
            .Set<Document>()
            .AddRange(
                new Document
                {
                    EquityIssuerId = stock.Id,
                    DocumentType = DocumentType.TenK,
                    ReportingDate = new DateOnly(2025, 2, 15),
                    ReportingForDate = new DateOnly(2024, 12, 31),
                    Content = CreateFile(),
                    SourceUrl = "https://sec.gov/1",
                },
                new Document
                {
                    EquityIssuerId = stock.Id,
                    DocumentType = DocumentType.TenQ,
                    ReportingDate = new DateOnly(2025, 5, 1),
                    ReportingForDate = new DateOnly(2025, 3, 31),
                    Content = CreateFile(),
                    SourceUrl = "https://sec.gov/2",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadDocumentsTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.Documents.Should().HaveCount(2);
        result.Documents.First().ReportingDate.Should().Be(new DateOnly(2025, 5, 1));
        result.Documents.Last().ReportingDate.Should().Be(new DateOnly(2025, 2, 15));
    }

    [Fact]
    public async Task LoadDocumentsTab_NoDocuments_ReturnsEmptyList()
    {
        EquityIssuer stock = CreateStock();
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadDocumentsTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.Documents.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadDocumentsTab_DoesNotReturnOtherStocksDocuments()
    {
        EquityIssuer apple = CreateStock("AAPL", "Apple Inc.");
        EquityIssuer msft = CreateStock("MSFT", "Microsoft Corp.", "0000789019");
        _dbContext
            .Set<Document>()
            .AddRange(
                new Document
                {
                    EquityIssuerId = apple.Id,
                    DocumentType = DocumentType.TenK,
                    ReportingDate = new DateOnly(2025, 2, 15),
                    ReportingForDate = new DateOnly(2024, 12, 31),
                    Content = CreateFile(),
                    SourceUrl = "https://sec.gov/1",
                },
                new Document
                {
                    EquityIssuerId = msft.Id,
                    DocumentType = DocumentType.TenQ,
                    ReportingDate = new DateOnly(2025, 5, 1),
                    ReportingForDate = new DateOnly(2025, 3, 31),
                    Content = CreateFile(),
                    SourceUrl = "https://sec.gov/2",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadDocumentsTab(apple);

        result.Documents.Should().HaveCount(1);
        result.Documents.Single().DocumentType.Should().Be(DocumentType.TenK);
    }

    // ── LoadInsiderTradingTab ───────────────────────────────────────────

    [Fact]
    public async Task LoadInsiderTradingTab_WithTransactions_ReturnsOrderedByTransactionDateDescending()
    {
        EquityIssuer stock = CreateStock();
        var owner = CreateInsiderOwner();
        _dbContext
            .Set<InsiderTransaction>()
            .AddRange(
                new InsiderTransaction
                {
                    EquityIssuerId = stock.Id,
                    InsiderOwnerId = owner.Id,
                    FilingDate = new DateOnly(2025, 3, 1),
                    TransactionDate = new DateOnly(2025, 2, 28),
                    TransactionCode = TransactionCode.Purchase,
                    Shares = 1_000,
                    PricePerShare = 150m,
                    SecurityTitle = "Common Stock",
                    AccessionNumber = "0001-25-000001",
                },
                new InsiderTransaction
                {
                    EquityIssuerId = stock.Id,
                    InsiderOwnerId = owner.Id,
                    FilingDate = new DateOnly(2025, 3, 15),
                    TransactionDate = new DateOnly(2025, 3, 14),
                    TransactionCode = TransactionCode.Sale,
                    Shares = 500,
                    PricePerShare = 155m,
                    SecurityTitle = "Common Stock",
                    AccessionNumber = "0001-25-000002",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadInsiderTradingTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.Transactions.Should().HaveCount(2);
        result.Transactions.First().TransactionDate.Should().Be(new DateOnly(2025, 3, 14));
        result.Transactions.Last().TransactionDate.Should().Be(new DateOnly(2025, 2, 28));
    }

    [Fact]
    public async Task LoadInsiderTradingTab_NoTransactions_ReturnsEmptyList()
    {
        EquityIssuer stock = CreateStock();
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadInsiderTradingTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.Transactions.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadInsiderTradingTab_IncludesInsiderOwnerNavigation()
    {
        EquityIssuer stock = CreateStock();
        var owner = CreateInsiderOwner("Tim Cook", "0001234567");
        _dbContext
            .Set<InsiderTransaction>()
            .Add(
                new InsiderTransaction
                {
                    EquityIssuerId = stock.Id,
                    InsiderOwnerId = owner.Id,
                    FilingDate = new DateOnly(2025, 3, 1),
                    TransactionDate = new DateOnly(2025, 2, 28),
                    TransactionCode = TransactionCode.Sale,
                    Shares = 50_000,
                    PricePerShare = 175m,
                    SecurityTitle = "Common Stock",
                    AccessionNumber = "0001-25-000010",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadInsiderTradingTab(stock);

        result.Transactions.Single().InsiderOwner.Should().NotBeNull();
        result.Transactions.Single().InsiderOwner.Name.Should().Be("Tim Cook");
    }

    // ── LoadCongressionalTradesTab ──────────────────────────────────────

    [Fact]
    public async Task LoadCongressionalTradesTab_WithTrades_ReturnsOrderedByTransactionDateDescending()
    {
        EquityIssuer stock = CreateStock();
        var member = CreateCongressMember("Nancy Pelosi");
        _dbContext
            .Set<CongressionalTrade>()
            .AddRange(
                new CongressionalTrade
                {
                    EquityIssuerId = stock.Id,
                    CongressMemberId = member.Id,
                    TransactionDate = new DateOnly(2025, 1, 10),
                    FilingDate = new DateOnly(2025, 2, 1),
                    TransactionType = CongressTransactionType.Purchase,
                    AssetName = "Apple Inc. Common Stock",
                    AmountFrom = 1_001,
                    OwnerType = "self",
                    AmountTo = 15_000,
                },
                new CongressionalTrade
                {
                    EquityIssuerId = stock.Id,
                    CongressMemberId = member.Id,
                    TransactionDate = new DateOnly(2025, 3, 20),
                    FilingDate = new DateOnly(2025, 4, 5),
                    TransactionType = CongressTransactionType.Sale,
                    AssetName = "Apple Inc. Options",
                    AmountFrom = 15_001,
                    OwnerType = "self",
                    AmountTo = 50_000,
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadCongressionalTradesTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.Trades.Should().HaveCount(2);
        result.Trades.First().TransactionDate.Should().Be(new DateOnly(2025, 3, 20));
        result.Trades.Last().TransactionDate.Should().Be(new DateOnly(2025, 1, 10));
    }

    [Fact]
    public async Task LoadCongressionalTradesTab_NoTrades_ReturnsEmptyList()
    {
        EquityIssuer stock = CreateStock();
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadCongressionalTradesTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.Trades.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadCongressionalTradesTab_IncludesCongressMemberNavigation()
    {
        EquityIssuer stock = CreateStock();
        var member = CreateCongressMember("Dan Crenshaw");
        _dbContext
            .Set<CongressionalTrade>()
            .Add(
                new CongressionalTrade
                {
                    EquityIssuerId = stock.Id,
                    CongressMemberId = member.Id,
                    TransactionDate = new DateOnly(2025, 2, 15),
                    FilingDate = new DateOnly(2025, 3, 1),
                    TransactionType = CongressTransactionType.Purchase,
                    AssetName = "Apple Inc.",
                    AmountFrom = 1_001,
                    OwnerType = "self",
                    AmountTo = 15_000,
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadCongressionalTradesTab(stock);

        result.Trades.Single().CongressMember.Should().NotBeNull();
        result.Trades.Single().CongressMember.Name.Should().Be("Dan Crenshaw");
    }

    // ── LoadPriceTab ────────────────────────────────────────────────────

    [Fact]
    public async Task LoadPriceTab_WithPrices_ReturnsPricesAndTechnicalIndicators()
    {
        EquityIssuer stock = CreateStock();
        // Insert enough prices to produce at least one SMA-20 value
        for (var i = 0; i < 30; i++)
        {
            _dbContext
                .Set<EquityDailyStockPrice>()
                .Add(
                    new EquityDailyStockPrice
                    {
                        Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            null
                        ),
                        Date = new DateOnly(2025, 1, 1).AddDays(i),
                        Open = 100m + i,
                        High = 102m + i,
                        Low = 99m + i,
                        Close = 101m + i,
                        AdjustedClose = 101m + i,
                        Volume = 10_000_000,
                    }
                );
        }
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.Prices.Should().HaveCount(30);
        result.Prices.First().Date.Should().Be(new DateOnly(2025, 1, 1));
        result.Prices.Last().Date.Should().Be(new DateOnly(2025, 1, 30));

        // SMA-20 should have 19 nulls then 11 values
        result.Sma20.Should().HaveCount(30);
        result.Sma20.Take(19).Should().AllSatisfy(v => v.Should().BeNull());
        result.Sma20.Skip(19).Should().AllSatisfy(v => v.Should().NotBeNull());

        // SMA-50 should be all null with only 30 data points
        result.Sma50.Should().HaveCount(30);
        result.Sma50.Should().AllSatisfy(v => v.Should().BeNull());

        // RSI-14 should have some non-null values (requires 15+ data points)
        result.Rsi14.Should().HaveCount(30);
        result.Rsi14.Skip(14).Should().AllSatisfy(v => v.Should().NotBeNull());

        // MACD lists should match price count
        result.MacdLine.Should().HaveCount(30);
        result.MacdSignal.Should().HaveCount(30);
        result.MacdHistogram.Should().HaveCount(30);
    }

    [Fact]
    public async Task LoadPriceTab_SecondaryListing_ReturnsOnlyItsExactSeries()
    {
        EquityIssuer stock = CreateStock("BRK-B", "Berkshire Hathaway Inc.");
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(stock, ["BRK-A"]);
        var date = new DateOnly(2026, 8, 3);
        var epsConcept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "EarningsPerShareDiluted",
        };
        _dbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                new EquityDailyStockPrice
                {
                    Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                        _dbContext,
                        stock,
                        "BRK-B"
                    ),
                    SourceTicker = "BRK-B",
                    Date = date,
                    Open = 299m,
                    High = 301m,
                    Low = 298m,
                    Close = 300m,
                    AdjustedClose = 300m,
                    Volume = 1_000,
                },
                new EquityDailyStockPrice
                {
                    Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                        _dbContext,
                        stock,
                        "BRK-A"
                    ),
                    SourceTicker = "BRK-A",
                    Date = date,
                    Open = 599_000m,
                    High = 601_000m,
                    Low = 598_000m,
                    Close = 600_000m,
                    AdjustedClose = 600_000m,
                    Volume = 100,
                }
            );
        _dbContext.Set<FinancialConcept>().Add(epsConcept);
        _dbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = epsConcept.Id,
                    Unit = "USD/shares",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2025, 1, 1),
                    PeriodEnd = new DateOnly(2025, 12, 31),
                    Value = 20m,
                    FiscalYear = 2025,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenK,
                    FiledDate = new DateOnly(2026, 2, 1),
                    AccessionNumber = "0000000000-26-000001",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(stock, "BRK-A");
        var metrics = await _service.LoadKeyMetrics(stock, "BRK-A");

        result.Ticker.Should().Be("BRK-A");
        result.Prices.Should().ContainSingle().Which.Close.Should().Be(600_000m);
        result.Prices.Should().OnlyContain(price => price.SourceTicker == "BRK-A");
        metrics.LatestClose.Should().Be(600_000m);
        metrics.EpsDiluted.Should().BeNull();
        metrics.PeRatio.Should().BeNull();
    }

    [Fact]
    public async Task LoadPriceTab_NoPrices_ReturnsEmptyListsAndEmptyIndicators()
    {
        EquityIssuer stock = CreateStock();
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(stock);

        result.Ticker.Should().Be("AAPL");
        result.Prices.Should().BeEmpty();
        result.Sma20.Should().BeEmpty();
        result.Sma50.Should().BeEmpty();
        result.Sma200.Should().BeEmpty();
        result.Rsi14.Should().BeEmpty();
        result.MacdLine.Should().BeEmpty();
        result.MacdSignal.Should().BeEmpty();
        result.MacdHistogram.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadPriceTab_PricesReturnedInAscendingDateOrder()
    {
        EquityIssuer stock = CreateStock();
        // Insert out of order
        _dbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                new EquityDailyStockPrice
                {
                    Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                        _dbContext,
                        stock,
                        null
                    ),
                    Date = new DateOnly(2025, 3, 3),
                    Open = 103m,
                    High = 105m,
                    Low = 102m,
                    Close = 104m,
                    AdjustedClose = 104m,
                    Volume = 10_000_000,
                },
                new EquityDailyStockPrice
                {
                    Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                        _dbContext,
                        stock,
                        null
                    ),
                    Date = new DateOnly(2025, 3, 1),
                    Open = 100m,
                    High = 102m,
                    Low = 99m,
                    Close = 101m,
                    AdjustedClose = 101m,
                    Volume = 12_000_000,
                },
                new EquityDailyStockPrice
                {
                    Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                        _dbContext,
                        stock,
                        null
                    ),
                    Date = new DateOnly(2025, 3, 2),
                    Open = 101m,
                    High = 103m,
                    Low = 100m,
                    Close = 102m,
                    AdjustedClose = 102m,
                    Volume = 11_000_000,
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(stock);

        result.Prices.Select(p => p.Date).Should().BeInAscendingOrder();
    }

    // Add one bar per close, on consecutive days starting at startDate. OHLC are all
    // set to the close so returns (close-based) are exactly the intended values.
    private void AddDailyPrices(EquityIssuer stock, DateOnly startDate, params decimal[] closes)
    {
        for (var i = 0; i < closes.Length; i++)
        {
            _dbContext
                .Set<EquityDailyStockPrice>()
                .Add(
                    new EquityDailyStockPrice
                    {
                        Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            null
                        ),
                        Date = startDate.AddDays(i),
                        Open = closes[i],
                        High = closes[i],
                        Low = closes[i],
                        Close = closes[i],
                        AdjustedClose = closes[i],
                        Volume = 1_000_000,
                    }
                );
        }
    }

    [Fact]
    public async Task LoadPriceTab_ComputesStockReturns()
    {
        EquityIssuer stock = CreateStock();
        // 6 bars: the close 5 bars before the last (100) is the base, latest 110 → +10%.
        AddDailyPrices(stock, new DateOnly(2025, 6, 2), 100m, 102m, 104m, 106m, 108m, 110m);
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(stock);

        result.Returns.Should().NotBeNull();
        result.Returns.FiveDay.Should().Be(10m);
        result.BenchmarkTicker.Should().Be("SPY");
    }

    [Fact]
    public async Task LoadPriceTab_WithBenchmark_ComputesBenchmarkReturns()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        EquityIssuer spy = CreateStock("SPY", "SPDR S&P 500 ETF", "0000884394");
        AddDailyPrices(stock, new DateOnly(2025, 6, 2), 100m, 102m, 104m, 106m, 108m, 110m); // +10%
        AddDailyPrices(spy, new DateOnly(2025, 6, 2), 100m, 101m, 102m, 103m, 104m, 105m); // +5%
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(stock);

        result.Returns.FiveDay.Should().Be(10m);
        result.BenchmarkReturns.Should().NotBeNull();
        result.BenchmarkReturns.FiveDay.Should().Be(5m);
    }

    [Fact]
    public async Task LoadPriceTab_NoBenchmarkTracked_BenchmarkReturnsNull()
    {
        EquityIssuer stock = CreateStock();
        AddDailyPrices(stock, new DateOnly(2025, 6, 2), 100m, 102m, 104m, 106m, 108m, 110m);
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(stock);

        result.BenchmarkReturns.Should().BeNull();
        result.BenchmarkTicker.Should().Be("SPY");
    }

    [Fact]
    public async Task LoadPriceTab_StockIsBenchmark_DoesNotCompareToItself()
    {
        EquityIssuer spy = CreateStock("SPY", "SPDR S&P 500 ETF", "0000884394");
        AddDailyPrices(spy, new DateOnly(2025, 6, 2), 100m, 102m, 104m, 106m, 108m, 110m);
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(spy);

        result.Returns.FiveDay.Should().Be(10m);
        result.BenchmarkReturns.Should().BeNull();
    }

    [Fact]
    public async Task LoadPriceTab_NoPrices_BenchmarkReturnsNullEvenWhenSpyExists()
    {
        EquityIssuer stock = CreateStock("AAPL", "Apple Inc.");
        EquityIssuer spy = CreateStock("SPY", "SPDR S&P 500 ETF", "0000884394");
        AddDailyPrices(spy, new DateOnly(2025, 6, 2), 100m, 101m, 102m, 103m, 104m, 105m);
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadPriceTab(stock);

        result.Prices.Should().BeEmpty();
        result.Returns.FiveDay.Should().BeNull();
        result.BenchmarkReturns.Should().BeNull();
    }

    // ── LoadHoldingsTab ─────────────────────────────────────────────────

    [Fact]
    public async Task LoadHoldingsTab_NullDate_SelectsLatestReportDate()
    {
        EquityIssuer stock = CreateStock();
        var holder = CreateInstitutionalHolder("Vanguard", "0001234567");
        // Single report date avoids GroupBy path that InMemory provider cannot translate
        _dbContext
            .Set<InstitutionalHolding>()
            .Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder.Id,
                    FilingDate = new DateOnly(2025, 5, 15),
                    ReportDate = new DateOnly(2025, 3, 31),
                    Value = 600_000,
                    Shares = 11_000,
                    ShareType = ShareType.Shares,
                    TitleOfClass = "COM",
                    AccessionNumber = "0001-25-000011",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadHoldingsTab(stock, null);

        result.SelectedDate.Should().Be(new DateOnly(2025, 3, 31));
        result.TotalShares.Should().Be(11_000);
        result.TotalValue.Should().Be(600_000);
        result.HolderCount.Should().Be(1);
        // The holder filed no 13F for the prior quarter, so its position is not counted as new.
        result.BucketCounts[PositionChangeType.New].Should().Be(0);
        result
            .GroupedHolders[PositionChangeType.NoPriorFiling]
            .Single()
            .CurrentShares.Should()
            .Be(11_000);
    }

    [Fact]
    public async Task LoadHoldingsTab_ExplicitDate_SelectsThatDate()
    {
        EquityIssuer stock = CreateStock();
        var holder = CreateInstitutionalHolder("BlackRock", "0009876543");
        _dbContext
            .Set<InstitutionalHolding>()
            .AddRange(
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder.Id,
                    FilingDate = new DateOnly(2025, 2, 14),
                    ReportDate = new DateOnly(2024, 12, 31),
                    Value = 500_000,
                    Shares = 10_000,
                    ShareType = ShareType.Shares,
                    TitleOfClass = "COM",
                    AccessionNumber = "0001-25-000020",
                },
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder.Id,
                    FilingDate = new DateOnly(2025, 5, 15),
                    ReportDate = new DateOnly(2025, 3, 31),
                    Value = 600_000,
                    Shares = 11_000,
                    ShareType = ShareType.Shares,
                    TitleOfClass = "COM",
                    AccessionNumber = "0001-25-000021",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadHoldingsTab(stock, new DateOnly(2024, 12, 31));

        result.SelectedDate.Should().Be(new DateOnly(2024, 12, 31));
        // The 2025-Q1 holding is not in this quarter's bucket; the holder filed no 13F for
        // 2024-Q3, so the single 10_000-share holding is not counted as new.
        result.BucketCounts[PositionChangeType.NoPriorFiling].Should().Be(1);
        result
            .GroupedHolders[PositionChangeType.NoPriorFiling]
            .Single()
            .CurrentShares.Should()
            .Be(10_000);
    }

    [Fact]
    public async Task LoadHoldingsTab_NoHoldings_ReturnsEmptyViewModel()
    {
        EquityIssuer stock = CreateStock();
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadHoldingsTab(stock, null);

        result.Ticker.Should().Be("AAPL");
        result.GroupedHolders.Should().BeEmpty();
        result.AvailableDates.Should().BeEmpty();
        result.TotalShares.Should().Be(0);
        result.TotalValue.Should().Be(0);
        result.HolderCount.Should().Be(0);
    }

    [Fact]
    public async Task LoadHoldingsTab_NoPreviousQuarter_OnlyPriorQuarterFilersAreNew()
    {
        EquityIssuer stock = CreateStock();
        EquityIssuer other = CreateStock("KO", "Coca-Cola Co.");
        var holder = CreateInstitutionalHolder("Fidelity", "0004445556");
        var buyer = CreateInstitutionalHolder("Wellington", "0004445557");

        // One quarter of data for this stock; the buyer filed the calendar quarter before
        // without it, the other holder filed no 13F then.
        _dbContext
            .Set<InstitutionalHolding>()
            .AddRange(
                new InstitutionalHolding
                {
                    EquityIssuerId = other.Id,
                    InstitutionalHolderId = buyer.Id,
                    FilingDate = new DateOnly(2024, 11, 14),
                    ReportDate = new DateOnly(2024, 9, 30),
                    Value = 1_000,
                    Shares = 10,
                    ShareType = ShareType.Shares,
                    TitleOfClass = "COM",
                    AccessionNumber = "0001-24-000041",
                },
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = buyer.Id,
                    FilingDate = new DateOnly(2025, 2, 14),
                    ReportDate = new DateOnly(2024, 12, 31),
                    Value = 200_000,
                    Shares = 4_000,
                    ShareType = ShareType.Shares,
                    TitleOfClass = "COM",
                    AccessionNumber = "0001-25-000041",
                },
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder.Id,
                    FilingDate = new DateOnly(2025, 2, 14),
                    ReportDate = new DateOnly(2024, 12, 31),
                    Value = 500_000,
                    Shares = 10_000,
                    ShareType = ShareType.Shares,
                    TitleOfClass = "COM",
                    AccessionNumber = "0001-25-000040",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadHoldingsTab(stock, new DateOnly(2024, 12, 31));

        // A first 13F proves no entry; only the holder that filed the quarter before is New.
        result
            .GroupedHolders[PositionChangeType.New]
            .Single()
            .InstitutionalHolderId.Should()
            .Be(buyer.Id);
        result
            .GroupedHolders[PositionChangeType.NoPriorFiling]
            .Single()
            .InstitutionalHolderId.Should()
            .Be(holder.Id);
        result.BucketCounts[PositionChangeType.SoldOut].Should().Be(0);
        result.BucketCounts[PositionChangeType.Increased].Should().Be(0);
        result.BucketCounts[PositionChangeType.Reduced].Should().Be(0);
        result.BucketCounts[PositionChangeType.Unchanged].Should().Be(0);
    }

    [Fact]
    public async Task LoadHoldingsTab_AvailableDatesOrderedDescending()
    {
        EquityIssuer stock = CreateStock();
        var holder = CreateInstitutionalHolder("T. Rowe Price", "0007778889");

        var dates = new[]
        {
            new DateOnly(2024, 6, 30),
            new DateOnly(2024, 9, 30),
            new DateOnly(2024, 12, 31),
            new DateOnly(2025, 3, 31),
        };

        foreach (var date in dates)
        {
            _dbContext
                .Set<InstitutionalHolding>()
                .Add(
                    new InstitutionalHolding
                    {
                        EquityIssuerId = stock.Id,
                        InstitutionalHolderId = holder.Id,
                        FilingDate = date.AddMonths(1),
                        ReportDate = date,
                        Value = 500_000,
                        Shares = 10_000,
                        ShareType = ShareType.Shares,
                        TitleOfClass = "COM",
                        AccessionNumber = $"0001-{date:yyyyMMdd}",
                    }
                );
        }
        await _dbContext.SaveChangesAsync();

        // Select the oldest date so the previous-quarter GroupBy path is not triggered
        // (selectedIndex == last index, so selectedIndex < Count - 1 is false)
        var oldestDate = new DateOnly(2024, 6, 30);
        var result = await _service.LoadHoldingsTab(stock, oldestDate);

        result.AvailableDates.Should().BeInDescendingOrder();
        result.AvailableDates.Should().HaveCount(4);
        result.AvailableDates.First().Should().Be(new DateOnly(2025, 3, 31));
    }

    [Fact]
    public async Task LoadHoldingsTab_MultipleHolders_AggregatesCorrectly()
    {
        EquityIssuer stock = CreateStock();
        var holder1 = CreateInstitutionalHolder("Vanguard", "0001000001");
        var holder2 = CreateInstitutionalHolder("BlackRock", "0001000002");
        var reportDate = new DateOnly(2025, 3, 31);

        _dbContext
            .Set<InstitutionalHolding>()
            .AddRange(
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder1.Id,
                    FilingDate = new DateOnly(2025, 5, 15),
                    ReportDate = reportDate,
                    Value = 500_000,
                    Shares = 10_000,
                    ShareType = ShareType.Shares,
                    TitleOfClass = "COM",
                    AccessionNumber = "0001-25-000050",
                },
                new InstitutionalHolding
                {
                    EquityIssuerId = stock.Id,
                    InstitutionalHolderId = holder2.Id,
                    FilingDate = new DateOnly(2025, 5, 15),
                    ReportDate = reportDate,
                    Value = 300_000,
                    Shares = 6_000,
                    ShareType = ShareType.Shares,
                    TitleOfClass = "COM",
                    AccessionNumber = "0001-25-000051",
                }
            );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadHoldingsTab(stock, reportDate);

        result.TotalShares.Should().Be(16_000);
        result.TotalValue.Should().Be(800_000);
        result.HolderCount.Should().Be(2);
        // Neither holder filed a 13F for the prior quarter, so neither position is new.
        result.BucketCounts[PositionChangeType.New].Should().Be(0);
        var byValue = result
            .GroupedHolders[PositionChangeType.NoPriorFiling]
            .OrderByDescending(e => e.CurrentValue)
            .ToList();
        byValue[0].CurrentValue.Should().Be(500_000);
        byValue[1].CurrentValue.Should().Be(300_000);
    }
}
