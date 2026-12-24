using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Repositories.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Holdings;

// Stored raw closes can already reflect a split. A ratio alone cannot establish their basis.
public class BacktestPriceLoaderSplitComparabilityTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly BacktestPriceLoader _loader;

    private static readonly Guid StockId = Guid.NewGuid();
    private static readonly Guid BenchmarkId = Guid.NewGuid();

    public BacktestPriceLoaderSplitComparabilityTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new PricesModuleConfiguration()
        );
        _loader = new BacktestPriceLoader(
            new EquityDailyStockPriceRepository(_dbContext),
            new EquityIssuerRepository(_dbContext),
            new StockSplitRepository(_dbContext),
            new BacktestPriceSeriesCache()
        );
    }

    public void Dispose() => _dbContext.Dispose();

    [Theory]
    [InlineData(500, 125, 4, 1)]
    [InlineData(125, 125, 4, 1)]
    [InlineData(10, 100, 1, 10)]
    [InlineData(125, 125, 0, 0)]
    [InlineData(124.8075, 134.18, 4, 1)]
    [InlineData(120.888, 120.91, 10, 1)]
    public async Task HeldSplit_RefusesEveryUncertifiedBasis(
        decimal before,
        decimal after,
        decimal numerator,
        decimal denominator
    )
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, SplitDate, numerator, denominator);
        await SeedPrices(stock, "ACME", (Start, before), (SplitDate, after), (End, after));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));

        var result = await Run(benchmark, [Snapshot(ReportDate)]);

        Assert.True(result.HasUncertifiedSplitPrices);
        Assert.Contains("captured split", result.Reason);
        Assert.Empty(result.Points);
        Assert.Equal(Start, result.StartDate);
        Assert.Equal(End, result.EndDate);
        Assert.Null(result.PortfolioSummary.CagrPercent);
    }

    // The stamp is written only after the whole series was rebased, so both sides of the split
    // sit on one basis and the holding's return is its plain close-to-close move.
    [Fact]
    public async Task HeldSplit_CertifiedForTheExactListing_IsCrossed()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedPrices(stock, "ACME", (Start, 125m), (SplitDate, 125m), (End, 137.5m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        await SeedSplit(stock, SplitDate, 4, 1);
        var split = await _dbContext.Set<StockSplit>().SingleAsync();
        split.EquityListingId = stock.Presentation.Listing.Id;
        split.PriceAdjustmentAppliedTime = SplitDate
            .AddDays(1)
            .ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        await _dbContext.SaveChangesAsync();

        var result = await Run(benchmark, [Snapshot(ReportDate)]);

        Assert.Null(result.Reason);
        Assert.False(result.HasUncertifiedSplitPrices);
        Assert.Equal(Start, result.StartDate);
        Assert.Equal(10m, result.PortfolioSummary.TotalReturnPercent);
    }

    // ACME is 0.025 percent of what the clone buys.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HeldSplit_OfATinyHolding_IsLeftOutOnlyForACallerThatAsks(bool allowPartial)
    {
        var (stock, benchmark) = await SeedStocks();
        var large = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "LARGE", Name: "Large");
        _dbContext.Set<EquityIssuer>().Add(large);
        await SeedSplit(stock, SplitDate, 4m, 1m);
        await SeedPrices(stock, "ACME", (Start, 500m), (SplitDate, 125m), (End, 125m));
        await SeedPrices(large, "LARGE", (Start, 100m), (End, 120m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var portfolio = Snapshot(ReportDate);
        portfolio.Positions.Add(new() { CommonStockId = large.Id, Value = 200_000_000 });

        var result = await _loader.RunBacktest(
            [portfolio],
            benchmark,
            "SPY",
            Start,
            End,
            allowPartial
        );

        Assert.Equal(!allowPartial, result.HasUncertifiedSplitPrices);
        Assert.Equal(allowPartial ? 120m : null, result.Points.LastOrDefault()?.PortfolioValue);
        Assert.Equal(allowPartial ? 0.03m : null, result.LeftOut?.MaximumPercent);
    }

    [Fact]
    public async Task BenchmarkSplit_RefusesReturn()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(benchmark, SplitDate, 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m), (End, 110m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (SplitDate, 100m), (End, 100m));
        Assert.True((await Run(benchmark, [Snapshot(ReportDate)])).HasUncertifiedSplitPrices);
    }

    [Fact]
    public async Task SplitAfterSale_DoesNotInvalidateWindow()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, SplitDate, 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m), (SplitDate, 100m), (End, 100m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var sold = new BacktestQuarterSnapshot
        {
            ReportDate = SplitDate.AddDays(-46),
            Positions = [],
        };
        var result = await Run(benchmark, [Snapshot(ReportDate), sold]);
        Assert.Null(result.Reason);
        Assert.Equal(Start, result.StartDate);
        Assert.Equal(End, result.EndDate);
    }

    [Fact]
    public async Task SplitOnSaleDate_StillRefusesOldPositionValuation()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, SplitDate, 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m), (SplitDate, 100m), (End, 100m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var sold = new BacktestQuarterSnapshot
        {
            ReportDate = SplitDate.AddDays(-45),
            Positions = [],
        };
        Assert.True((await Run(benchmark, [Snapshot(ReportDate), sold])).HasUncertifiedSplitPrices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BoughtAfterSplit_RequiresPostSplitEntryClose(bool postSplitBar)
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, SplitDate, 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m), (End, 110m));
        if (postSplitBar)
            await SeedPrices(stock, "ACME", (SplitDate, 100m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var cash = new BacktestQuarterSnapshot { ReportDate = ReportDate, Positions = [] };
        var bought = Snapshot(SplitDate.AddDays(-44));
        var result = await Run(benchmark, [cash, bought]);
        Assert.Equal(!postSplitBar, result.HasUncertifiedSplitPrices);
        if (postSplitBar)
            Assert.Equal(10m, result.PortfolioSummary.TotalReturnPercent);
        else
            Assert.Empty(result.Points);
    }

    // Nothing was compared across the split yet: the holding is valued at its last close until one
    // of the new basis is stored, which is the day the window becomes unavailable.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeptHolding_IsBlockedByASplitOnlyOnceACloseFollowsIt(bool closeAfterSplit)
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, End.AddDays(-1), 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m), (End.AddDays(-2), 110m));
        if (closeAfterSplit)
            await SeedPrices(stock, "ACME", (End, 27.5m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));

        var result = await Run(benchmark, [Snapshot(ReportDate)]);

        Assert.Equal(closeAfterSplit, result.HasUncertifiedSplitPrices);
        if (!closeAfterSplit)
        {
            Assert.Null(result.Reason);
            Assert.Equal(End, result.EndDate);
            Assert.Equal(10m, result.PortfolioSummary.TotalReturnPercent);
        }
    }

    // A purchase and a sale happen on their day, so there an old close is refused as soon as the
    // split is effective, whether or not a new one ever follows.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstPortfolio_BoughtAfterTheSplitAtAnOldClose_Refuses(bool laterClose)
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, Start, 4, 1);
        await SeedPrices(stock, "ACME", (Start.AddDays(-3), 100m));
        if (laterClose)
            await SeedPrices(stock, "ACME", (Start.AddDays(1), 25m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));

        var result = await Run(benchmark, [Snapshot(ReportDate)]);

        Assert.True(result.HasUncertifiedSplitPrices);
        Assert.Empty(result.Points);
    }

    [Fact]
    public async Task LaterPortfolio_BoughtAfterTheSplitAtItsLastClose_Refuses()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, SplitDate, 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var cash = new BacktestQuarterSnapshot { ReportDate = ReportDate, Positions = [] };

        var result = await Run(benchmark, [cash, Snapshot(SplitDate.AddDays(-44))]);

        Assert.True(result.HasUncertifiedSplitPrices);
        Assert.Empty(result.Points);
    }

    [Fact]
    public async Task Holding_SoldAfterTheSplitAtItsLastClose_Refuses()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, SplitDate, 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var sold = new BacktestQuarterSnapshot
        {
            ReportDate = SplitDate.AddDays(-44),
            Positions = [],
        };

        var result = await Run(benchmark, [Snapshot(ReportDate), sold]);

        Assert.True(result.HasUncertifiedSplitPrices);
        Assert.Empty(result.Points);
    }

    [Fact]
    public async Task BenchmarkSplit_WithoutALaterClose_StillRefuses()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(benchmark, End, 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m), (End, 110m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End.AddDays(-1), 100m));

        var result = await Run(benchmark, [Snapshot(ReportDate)]);

        Assert.Equal(
            [new BacktestBlockingSplit("SPY", End) { IsBenchmark = true }],
            result.BlockingSplits
        );
        Assert.Contains("the benchmark SPY on 2026-03-23", result.Reason);
    }

    // The earliest split is in the portfolio bought last, so a simulation that stopped at the first
    // one it met would name another. The one after the sale is crossed by nobody.
    [Fact]
    public async Task BlockingSplits_NamesThoseOfEveryPortfolioOldestFirst()
    {
        var (stock, benchmark) = await SeedStocks();
        EquityIssuer later = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ZETA",
            Name: "Zeta Corp"
        );
        _dbContext.Set<EquityIssuer>().Add(later);
        await _dbContext.SaveChangesAsync();
        var rebalance = SplitDate.AddDays(4);
        await SeedSplit(stock, rebalance.AddDays(-1), 4, 1);
        await SeedSplit(stock, rebalance.AddDays(2), 2, 1);
        await SeedSplit(later, rebalance.AddDays(-2), 1, 10);
        await SeedPrices(stock, "ACME", (Start, 100m), (End, 100m));
        await SeedPrices(later, "ZETA", (rebalance.AddDays(-3), 1m), (End, 10m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var second = new BacktestQuarterSnapshot
        {
            ReportDate = rebalance.AddDays(-45),
            Positions = [new BacktestPosition { CommonStockId = later.Id, Value = 50_000 }],
        };

        var result = await Run(benchmark, [Snapshot(ReportDate), second]);

        Assert.Equal(
            [
                new BacktestBlockingSplit("ZETA", rebalance.AddDays(-2)),
                new BacktestBlockingSplit("ACME", rebalance.AddDays(-1)),
            ],
            result.BlockingSplits
        );
        Assert.Contains("the captured split of ZETA on 2026-03-12 and 1 more", result.Reason);
    }

    [Fact]
    public async Task SiblingListingSplit_DoesNotInvalidatePrimary()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, SplitDate, 4, 1);
        (await _dbContext.Set<StockSplit>().SingleAsync()).PriceSeriesTicker = "ACME-B";
        await _dbContext.SaveChangesAsync();
        await SeedPrices(stock, "ACME", (Start, 100m), (End, 110m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var result = await Run(benchmark, [Snapshot(ReportDate)]);
        Assert.Null(result.Reason);
        Assert.Equal(10m, result.PortfolioSummary.TotalReturnPercent);
    }

    [Fact]
    public async Task SplitBeforeRequestedStart_WithFreshClose_PreservesFullWindow()
    {
        var (stock, benchmark) = await SeedStocks();
        await SeedSplit(stock, Start.AddDays(-1), 4, 1);
        await SeedPrices(stock, "ACME", (Start, 100m), (End, 110m));
        await SeedPrices(benchmark, "SPY", (Start, 100m), (End, 100m));
        var result = await Run(benchmark, [Snapshot(ReportDate)]);
        Assert.Null(result.Reason);
        Assert.Equal(Start, result.StartDate);
        Assert.Equal(10m, result.PortfolioSummary.TotalReturnPercent);
    }

    private static readonly DateOnly Start = new(2026, 3, 2);
    private static readonly DateOnly End = new(2026, 3, 23);
    private static readonly DateOnly SplitDate = new(2026, 3, 10);
    private static readonly DateOnly ReportDate = new(2026, 1, 15);

    private Task<BacktestResult> Run(
        EquityIssuer benchmark,
        IReadOnlyList<BacktestQuarterSnapshot> snapshots
    ) => _loader.RunBacktest(snapshots, benchmark, "SPY", Start, End);

    private BacktestQuarterSnapshot Snapshot(DateOnly reportDate) =>
        new()
        {
            ReportDate = reportDate,
            Positions =
            [
                new BacktestPosition
                {
                    CommonStockId = StockId,
                    Shares = 100,
                    Value = 50_000,
                },
            ],
        };

    private async Task<(EquityIssuer Stock, EquityIssuer Benchmark)> SeedStocks()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: StockId,
            Ticker: "ACME",
            Name: "Acme Corp"
        );
        EquityIssuer benchmark = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: BenchmarkId,
            Ticker: "SPY",
            Name: "SPDR S&P 500"
        );
        _dbContext.Set<EquityIssuer>().AddRange(stock, benchmark);
        await _dbContext.SaveChangesAsync();
        return (stock, benchmark);
    }

    private async Task SeedSplit(
        EquityIssuer stock,
        DateOnly effectiveDate,
        decimal numerator,
        decimal denominator
    )
    {
        _dbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EffectiveDate = effectiveDate,
                    Numerator = numerator,
                    Denominator = denominator,
                    PriceSeriesTicker = stock.Presentation.Listing.Ticker,
                }
            );
        await _dbContext.SaveChangesAsync();
    }

    private async Task SeedPrices(
        EquityIssuer stock,
        string listedTicker,
        params (DateOnly Date, decimal Close)[] bars
    )
    {
        foreach (var (date, close) in bars)
        {
            _dbContext
                .Set<EquityDailyStockPrice>()
                .Add(
                    new EquityDailyStockPrice
                    {
                        Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            stock,
                            listedTicker
                        ),
                        SourceTicker = listedTicker,
                        Date = date,
                        Open = close,
                        High = close,
                        Low = close,
                        Close = close,
                        AdjustedClose = close,
                        Volume = 1_000,
                    }
                );
        }
        await _dbContext.SaveChangesAsync();
    }
}
