using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.Data;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;

namespace Equibles.IntegrationTests.Holdings;

public class SmartMoneyIndexManagerTests : IDisposable
{
    private static readonly DateOnly AsOf = new(2026, 1, 2);
    private static readonly DateOnly ReportDate = new(2025, 9, 30);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly SmartMoneyIndexManager _manager;

    public SmartMoneyIndexManagerTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new HoldingsModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new CommonStocksModuleConfiguration(),
            new PricesModuleConfiguration(),
            new ErrorsModuleConfiguration()
        );
        SetLastScoringRound(DateTimeOffset.UtcNow);
        _manager = new SmartMoneyIndexManager(
            new FundScoreRepository(_dbContext),
            new FundScoringStatus(new WorkerCycleRepository(_dbContext)),
            new InstitutionalHolderRepository(_dbContext),
            new InstitutionalHoldingRepository(_dbContext),
            new EquityIssuerRepository(_dbContext),
            new BacktestPriceLoader(
                new EquityDailyStockPriceRepository(_dbContext),
                new EquityIssuerRepository(_dbContext),
                new StockSplitRepository(_dbContext),
                new BacktestPriceSeriesCache()
            )
        );
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    [Fact]
    public async Task Build_TopFundsWithConsensus_BuildsEqualWeightedIndexAndTracksPerformance()
    {
        SeedBenchmark();
        EquityIssuer doubler = AddStock("AAA", "Alpha Co", start: 100m, end: 200m); // doubles
        EquityIssuer flat = AddStock("BBB", "Beta Co", start: 100m, end: 100m); // flat
        EquityIssuer solo = AddStock("CCC", "Gamma Co", start: 100m, end: 100m);

        // Three top funds. AAA held by all three, BBB by two, CCC by one.
        SeedFund("0000000001", alpha: 30m, (doubler, 60), (flat, 40));
        SeedFund("0000000002", alpha: 20m, (doubler, 50), (solo, 50));
        SeedFund("0000000003", alpha: 10m, (doubler, 70), (flat, 30));

        var result = await _manager.Build(
            AsOf,
            topFunds: 10,
            maxConstituents: 25,
            minConsensus: 2,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        result.Reason.Should().BeNull();
        result.FundCount.Should().Be(3);
        result.ConstructionDate.Should().Be(ReportDate);

        // CCC is held by a single fund and falls below the consensus threshold.
        result.Constituents.Select(c => c.Ticker).Should().BeEquivalentTo(["AAA", "BBB"]);
        result.Constituents.Should().OnlyContain(c => c.IndexWeightPercent == 50m);
        result.Constituents.Single(c => c.Ticker == "AAA").HeldByCount.Should().Be(3);
        result.Constituents.Single(c => c.Ticker == "BBB").HeldByCount.Should().Be(2);

        // Equal-weighted basket: AAA doubles (+100%), BBB flat (0%) => ~+50% over the window.
        result.Backtest.Points.Should().NotBeEmpty();
        result.Backtest.PortfolioSummary.TotalReturnPercent.Should().BeApproximately(50m, 1m);
        result.Backtest.BenchmarkSummary.TotalReturnPercent.Should().BeApproximately(0m, 0.01m);
    }

    [Fact]
    public async Task Build_UnknownBenchmark_ReturnsReasonAndNoConstituents()
    {
        SeedBenchmark();

        var result = await _manager.Build(AsOf, benchmarkTicker: "NOSUCHTICKER");

        result.Constituents.Should().BeEmpty();
        result.Reason.Should().Contain("not known");
    }

    [Fact]
    public async Task Build_NoFundScores_ReturnsReason()
    {
        SeedBenchmark();

        var result = await _manager.Build(AsOf, benchmarkTicker: "SPY");

        result.Constituents.Should().BeEmpty();
        result.FundCount.Should().Be(0);
        result.Reason.Should().Contain("No fund scores");
    }

    // Scoring stands still: the scores still in date are a part of them, and a basket of their top
    // funds would be another index under the same name.
    [Fact]
    public async Task Build_LastScoringRoundDaysAgo_ReturnsReasonInsteadOfABasketOfTheRest()
    {
        SeedBenchmark();
        EquityIssuer a = AddStock("AAA", "Alpha Co", 100m, 200m);
        SeedFund("0000000001", alpha: 30m, (a, 100));
        SeedFund("0000000002", alpha: 20m, (a, 100));
        SetLastScoringRound(DateTimeOffset.UtcNow.AddDays(-4));

        var result = await _manager.Build(AsOf, minConsensus: 2, benchmarkTicker: "SPY");

        result.Constituents.Should().BeEmpty();
        result.Reason.Should().Contain("not available until the fund scores");
    }

    [Fact]
    public async Task Build_NoStockMeetsConsensus_ReturnsReason()
    {
        SeedBenchmark();
        EquityIssuer a = AddStock("AAA", "Alpha Co", 100m, 200m);
        EquityIssuer b = AddStock("BBB", "Beta Co", 100m, 100m);

        // Two funds with entirely disjoint portfolios — nothing is held by both.
        SeedFund("0000000001", alpha: 30m, (a, 100));
        SeedFund("0000000002", alpha: 20m, (b, 100));

        var result = await _manager.Build(AsOf, minConsensus: 2, benchmarkTicker: "SPY");

        result.FundCount.Should().Be(2);
        result.Constituents.Should().BeEmpty();
        result.Reason.Should().Contain("No stock");
    }

    // A principal-amount (bond) row is not a stock holding, so it never counts toward consensus.
    [Fact]
    public async Task Build_BondRowsOfAnIssuer_DoNotCountAsConsensus()
    {
        SeedBenchmark();
        EquityIssuer a = AddStock("AAA", "Alpha Co", 100m, 200m);
        EquityIssuer b = AddStock("BBB", "Beta Co", 100m, 100m);
        var first = SeedFund("0000000001", alpha: 30m, (a, 100));
        var second = SeedFund("0000000002", alpha: 20m, (a, 100));
        foreach (var holder in new[] { first, second })
        {
            _dbContext
                .Set<InstitutionalHolding>()
                .Add(
                    new InstitutionalHolding
                    {
                        InstitutionalHolderId = holder.Id,
                        EquityIssuerId = b.Id,
                        ReportDate = ReportDate,
                        FilingDate = ReportDate.AddDays(20),
                        Shares = 5_000,
                        Value = 5_000,
                        ShareType = ShareType.Principal,
                    }
                );
        }
        _dbContext.SaveChanges();

        var result = await _manager.Build(AsOf, minConsensus: 2, benchmarkTicker: "SPY");

        result.Constituents.Select(c => c.Ticker).Should().Equal("AAA");
    }

    [Fact]
    public async Task Build_TopFundsHaveNoHoldingsOnFile_ReturnsReasonAndZeroFundCount()
    {
        // A scored fund exists and resolves, but has zero 13F holdings on file,
        // so LoadLatestPortfolio yields nothing and fundPortfolios stays empty.
        // This is distinct from "no scores": the fund ranked, it just has no portfolio.
        SeedBenchmark();
        SeedFund("0000000001", alpha: 30m);

        var result = await _manager.Build(AsOf, benchmarkTicker: "SPY");

        result.FundCount.Should().Be(0);
        result.Constituents.Should().BeEmpty();
        result.Reason.Should().Contain("no holdings on file");
    }

    [Fact]
    public async Task Build_FundWithLater13DGStake_BuildsFromItsLatest13FPortfolio()
    {
        SeedBenchmark();
        EquityIssuer doubler = AddStock("AAA", "Alpha Co", start: 100m, end: 200m);
        EquityIssuer flat = AddStock("BBB", "Beta Co", start: 100m, end: 100m);
        EquityIssuer stake = AddStock("MOON", "Mooning Co", start: 100m, end: 100m);

        var first = SeedFund("0000000001", alpha: 30m, (doubler, 60), (flat, 40));
        SeedFund("0000000002", alpha: 20m, (doubler, 50), (flat, 50));
        SeedFund("0000000003", alpha: 10m, (doubler, 70), (flat, 30));

        // The top fund files a Schedule 13D after its latest 13F quarter. The event-date row is
        // a single stake, not a portfolio — it must not become the fund's "latest portfolio"
        // (a 100%-weight single holding) nor shift the construction date to the event date.
        _dbContext
            .Set<InstitutionalHolding>()
            .Add(
                new InstitutionalHolding
                {
                    InstitutionalHolderId = first.Id,
                    EquityIssuerId = stake.Id,
                    ReportDate = new DateOnly(2025, 12, 1),
                    FilingDate = new DateOnly(2025, 12, 6),
                    FilingType = FilingType.Schedule13D,
                    Shares = 1_000_000,
                    Value = 1_000_000,
                }
            );
        _dbContext.SaveChanges();

        var result = await _manager.Build(
            AsOf,
            topFunds: 10,
            maxConstituents: 25,
            minConsensus: 2,
            windowYears: 3,
            benchmarkTicker: "SPY"
        );

        result.Reason.Should().BeNull();
        result.FundCount.Should().Be(3);
        result.ConstructionDate.Should().Be(ReportDate);
        result.Constituents.Select(c => c.Ticker).Should().BeEquivalentTo(["AAA", "BBB"]);
        result.Constituents.Single(c => c.Ticker == "AAA").HeldByCount.Should().Be(3);
        result.Constituents.Single(c => c.Ticker == "BBB").HeldByCount.Should().Be(3);
    }

    private void SeedBenchmark()
    {
        AddStock("SPY", "S&P 500 ETF", start: 100m, end: 100m);
    }

    private EquityIssuer AddStock(string ticker, string name, decimal start, decimal end)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        Equibles.TestSupport.NativeListingSeed.ForStock(_dbContext, stock);
        AddPrice(stock, new DateOnly(2025, 11, 1), start);
        AddPrice(stock, AsOf, end);
        _dbContext.SaveChanges();
        return stock;
    }

    private InstitutionalHolder SeedFund(
        string cik,
        decimal alpha,
        params (EquityIssuer Stock, long Value)[] positions
    )
    {
        var holder = new InstitutionalHolder { Cik = cik, Name = $"Fund {cik}" };
        _dbContext.Set<InstitutionalHolder>().Add(holder);

        foreach (var (stock, value) in positions)
        {
            _dbContext
                .Set<InstitutionalHolding>()
                .Add(
                    new InstitutionalHolding
                    {
                        InstitutionalHolderId = holder.Id,
                        EquityIssuerId = stock.Id,
                        ReportDate = ReportDate,
                        FilingDate = ReportDate.AddDays(20),
                        Shares = value,
                        Value = value,
                    }
                );
        }

        _dbContext
            .Set<FundScore>()
            .Add(
                new FundScore
                {
                    InstitutionalHolderId = holder.Id,
                    WindowYears = 3,
                    BenchmarkTicker = "SPY",
                    WindowStart = DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-3),
                    WindowEnd = DateOnly.FromDateTime(DateTime.UtcNow),
                    AlphaPercent = alpha,
                }
            );

        _dbContext.SaveChanges();
        return holder;
    }

    private void SetLastScoringRound(DateTimeOffset completedAt)
    {
        var name = FundScoringManager.RoundName(3, "SPY");
        var round = _dbContext.Set<WorkerCycle>().Find(name);
        if (round == null)
        {
            round = new WorkerCycle { WorkerName = name };
            _dbContext.Add(round);
        }
        round.CompletedAt = completedAt;
        _dbContext.SaveChanges();
    }

    private void AddPrice(EquityIssuer stock, DateOnly date, decimal close)
    {
        _dbContext
            .Set<EquityDailyStockPrice>()
            .Add(
                new EquityDailyStockPrice
                {
                    Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                        _dbContext,
                        stock,
                        stock.Presentation.Listing.Ticker
                    ),
                    SourceTicker = stock.Presentation.Listing.Ticker,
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
}
