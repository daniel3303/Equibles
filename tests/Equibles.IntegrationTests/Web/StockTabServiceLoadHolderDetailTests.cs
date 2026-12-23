using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Finra.Data;
using Equibles.Finra.Repositories;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data;
using Equibles.Prices.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Web.Services;
using Equibles.Web.ViewModels.Stocks;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// Every StockTabService Load* method has tests except <c>LoadHolderDetail</c>,
/// which was 14/14 lines zero-hit in the local cobertura baseline. It backs the
/// `~/Stocks/{ticker}/Holders/{cik}` page. This pins its two load-bearing
/// clauses: the <c>InstitutionalHolderId == holder.Id</c> filter (must NOT leak
/// other holders' positions in the same stock) and the ReportDate-descending
/// order. A regression in either silently shows the wrong fund's holdings.
/// </summary>
public class StockTabServiceLoadHolderDetailTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly StockTabService _service;

    public StockTabServiceLoadHolderDetailTests()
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
            new EquityIssuerRepository(_dbContext),
            stockSplitRepository: new StockSplitRepository(_dbContext)
        );
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task LoadHolderDetail_FiltersToHolderAndOrdersByReportDateDescending()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var holder = new InstitutionalHolder { Cik = "0001067983", Name = "Berkshire" };
        var otherHolder = new InstitutionalHolder { Cik = "0000102909", Name = "Vanguard" };
        _dbContext.AddRange(stock, holder, otherHolder);

        InstitutionalHolding Holding(InstitutionalHolder h, DateOnly report, long shares) =>
            new()
            {
                EquityIssuerId = stock.Id,
                InstitutionalHolderId = h.Id,
                FilingDate = report.AddDays(30),
                ReportDate = report,
                Value = shares * 10,
                Shares = shares,
            };

        _dbContext.AddRange(
            Holding(holder, new DateOnly(2024, 9, 30), 100),
            Holding(holder, new DateOnly(2024, 12, 31), 150),
            // Same stock, different holder — must be excluded by the holder filter.
            Holding(otherHolder, new DateOnly(2024, 12, 31), 999)
        );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadHolderDetail(stock, holder);

        result.Should().BeOfType<HolderDetailViewModel>();
        result.Stock.Presentation.Listing.Ticker.Should().Be("AAPL");
        result.Holder.Name.Should().Be("Berkshire");
        result.Holdings.Should().HaveCount(2);
        result
            .Holdings.Select(h => h.ReportDate)
            .Should()
            .ContainInOrder(new DateOnly(2024, 12, 31), new DateOnly(2024, 9, 30));
        result.Holdings.Should().OnlyContain(h => h.InstitutionalHolderId == holder.Id);
    }

    // A quarter can carry shares, calls and puts side by side, and a 13G event row between
    // quarter ends: each line changes against its own earlier quarter.
    [Fact]
    public async Task LoadHolderDetail_SeveralLinesAQuarter_ComparesEachLineWithItsOwnEarlierQuarter()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var holder = new InstitutionalHolder { Cik = "0001446194", Name = "Market Maker" };
        _dbContext.AddRange(stock, holder);
        var earlier = new DateOnly(2025, 3, 31);
        var latest = new DateOnly(2025, 6, 30);

        InstitutionalHolding Line(
            DateOnly report,
            long shares,
            OptionType? option = null,
            FilingType type = FilingType.Form13F
        ) =>
            new()
            {
                EquityIssuerId = stock.Id,
                InstitutionalHolderId = holder.Id,
                FilingDate = report.AddDays(30),
                ReportDate = report,
                Value = shares * 10,
                Shares = shares,
                OptionType = option,
                FilingType = type,
            };

        var shares = Line(latest, 10_000_000);
        var call = Line(latest, 5_000_000, OptionType.Call);
        var put = Line(latest, 4_000_000, OptionType.Put);
        _dbContext.AddRange(
            shares,
            call,
            put,
            Line(earlier, 9_000_000),
            Line(earlier, 2_500_000, OptionType.Call),
            Line(new DateOnly(2025, 5, 12), 20_000_000, type: FilingType.Schedule13G)
        );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadHolderDetail(stock, holder);

        result.Holdings.Should().HaveCount(5);
        result.ChangePercent[shares.Id].Should().BeApproximately(11.1, 0.05);
        result.ChangePercent[call.Id].Should().BeApproximately(100.0, 0.05);
        result.ChangePercent.Should().NotContainKey(put.Id);
    }

    [Fact]
    public async Task LoadHolderDetail_ShareEventConfirmedOnlyOnAMirrorListing_RestatesThePosition()
    {
        // HON's shape: the US series carries the spin-off price factor, the Euronext mirror the
        // 1:2 the issuer's counts confirm; the loader must bring the mirror's row to the scope.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "HON",
            Name: "Honeywell"
        );
        var holder = new InstitutionalHolder { Cik = "0000102909", Name = "Vanguard" };
        var mirror = new EquityListing
        {
            Ticker = "1HON",
            MarketCountryCode = "IT",
            MarketIdentifierCode = "BGEM",
            Security = new EquitySecurity { Issuer = stock },
        };
        _dbContext.AddRange(stock, holder, mirror);
        var eventDate = new DateOnly(2026, 6, 29);
        _dbContext.AddRange(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                Listing = stock.Presentation.Listing,
                PriceSeriesTicker = "HON",
                EffectiveDate = eventDate,
                Numerator = 1907m,
                Denominator = 2000m,
                ShareCountEvidence = StockSplitShareCountEvidence.Contradicted,
            },
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                Listing = mirror,
                PriceSeriesTicker = "1HON",
                EffectiveDate = eventDate,
                Numerator = 1m,
                Denominator = 2m,
                ShareCountEvidence = StockSplitShareCountEvidence.Confirmed,
            },
            new InstitutionalHolding
            {
                EquityIssuerId = stock.Id,
                InstitutionalHolderId = holder.Id,
                FilingDate = new DateOnly(2026, 5, 9),
                ReportDate = new DateOnly(2026, 3, 31),
                Value = 1_000,
                Shares = 63_161_731,
            }
        );
        await _dbContext.SaveChangesAsync();

        var result = await _service.LoadHolderDetail(stock, holder);

        result.Holdings.Single().Shares.Should().Be(31_580_866);
    }
}
