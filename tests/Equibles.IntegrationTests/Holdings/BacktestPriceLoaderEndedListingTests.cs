using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// A filing reaches the clone 45 days after its quarter, so it can report a listing that ended in
/// between. The last close is carried forward for weekends and holidays, never to buy such a listing.
/// </summary>
public class BacktestPriceLoaderEndedListingTests : IDisposable
{
    private static readonly DateOnly FirstReport = new(2025, 3, 31);
    private static readonly DateOnly SecondReport = new(2025, 6, 30);
    private static readonly DateOnly FirstDay = HoldingsBacktestCalculator.RebalanceDateOf(
        FirstReport
    );
    private static readonly DateOnly SecondDay = HoldingsBacktestCalculator.RebalanceDateOf(
        SecondReport
    );
    private static readonly DateOnly End = SecondDay.AddDays(30);

    private readonly EquiblesFinancialDbContext _dbContext = TestDbContextFactory.Create(
        new CorporateActionsModuleConfiguration(),
        new CommonStocksModuleConfiguration(),
        new PricesModuleConfiguration()
    );
    private readonly BacktestPriceSeriesCache _cache = new();
    private readonly EquityIssuer _benchmark = EquityIssuerSeed.Create(Ticker: "SPY", Name: "SPY");
    private readonly EquityIssuer _held = EquityIssuerSeed.Create(Ticker: "HELD", Name: "Held");

    public BacktestPriceLoaderEndedListingTests()
    {
        _dbContext.AddRange(_benchmark, _held);
        AddPrices(_benchmark, "SPY", (FirstDay, 100m), (SecondDay, 100m), (End, 100m));
        AddPrices(_held, "HELD", (FirstDay, 10m), (SecondDay, 10m), (End, 12m));
    }

    public void Dispose()
    {
        _cache.Dispose();
        _dbContext.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunBacktest_ListingEndedBeforeTheRebalance_IsNotBoughtAtItsLastClose(
        bool allowPartial
    )
    {
        var gone = Ended("GONE", SecondDay.AddDays(-1));
        AddPrices(gone, "GONE", (FirstDay, 50m), (SecondDay.AddDays(-1), 50m));

        var result = await Run([Portfolio(SecondReport, _held, gone)], SecondDay, allowPartial);

        result.Reason.Should().BeNull();
        result.StartDate.Should().Be(SecondDay);
        // The whole portfolio rides HELD from 10 to 12; half of it frozen in GONE would show +10%.
        result.Points[^1].PortfolioValue.Should().Be(120m);
        result.Coverage.AverageLongPercent.Should().Be(50m);
        result.Coverage.AverageUnpricedPercent.Should().Be(50m);
        result.Coverage.AverageEndedPercent.Should().Be(50m);
        result.Coverage.EndedHoldings.Should().Be(1);
        result.UnresolvedExits.Should().BeNull();
    }

    [Fact]
    public async Task RunBacktest_ListingEndsWhileHeld_StaysAtItsLastCloseUntilTheRebalanceAndIsReported()
    {
        var endedOn = FirstDay.AddDays(20);
        var gone = Ended("GONE", endedOn);
        // The close after the end belongs to whatever took the ticker over.
        AddPrices(
            gone,
            "GONE",
            (FirstDay, 50m),
            (endedOn.AddDays(-1), 25m),
            (endedOn.AddDays(15), 500m)
        );

        var result = await Run([
            Portfolio(FirstReport, _held, gone),
            Portfolio(SecondReport, _held, gone),
        ]);

        result.Reason.Should().BeNull();
        result.Points.Single(p => p.Date == SecondDay).PortfolioValue.Should().Be(75m);
        // From the rebalance on, all 75 ride HELD from 10 to 12.
        result.Points[^1].PortfolioValue.Should().Be(90m);
        result
            .UnresolvedExits.Holdings.Should()
            .Equal(
                new BacktestUnresolvedExit(
                    "GONE",
                    endedOn,
                    endedOn.AddDays(-1),
                    SecondDay,
                    33.3333m
                )
            );
        result.UnresolvedExits.MaximumPercent.Should().Be(33.34m);
        result.Coverage.EndedHoldings.Should().Be(1);
        result.Coverage.AverageEndedPercent.Should().Be(25m);
    }

    // No later rebalance sells it, so it is carried to the end of the window.
    [Fact]
    public async Task RunBacktest_ListingEndsInTheLastPortfolio_IsHeldToTheEndOfTheWindow()
    {
        var gone = Ended("GONE", SecondDay.AddDays(5));
        AddPrices(gone, "GONE", (SecondDay, 50m), (SecondDay.AddDays(5), 50m));

        var result = await Run([Portfolio(SecondReport, _held, gone)], SecondDay);

        result.Points[^1].PortfolioValue.Should().Be(110m);
        var exit = result.UnresolvedExits.Holdings.Should().ContainSingle().Subject;
        exit.HeldUntil.Should().Be(End);
        exit.Percent.Should().Be(50m);
    }

    // The listing's last session is still a day it can be bought on.
    [Fact]
    public async Task RunBacktest_ListingEndsOnTheRebalanceDay_IsBoughtAndReported()
    {
        var gone = Ended("GONE", SecondDay);
        AddPrices(gone, "GONE", (SecondDay, 50m));

        var result = await Run([Portfolio(SecondReport, _held, gone)], SecondDay);

        result.Coverage.AverageLongPercent.Should().Be(100m);
        result.UnresolvedExits.Count.Should().Be(1);
    }

    // Nothing the clone holds crosses a split that took effect after the listing ended; one before
    // the end keeps refusing the window.
    [Theory]
    [InlineData(30, false)]
    [InlineData(10, true)]
    public async Task RunBacktest_UnconfirmedSplitOfAnEndedListing_CountsOnlyUpToItsEnd(
        int splitAfterDays,
        bool refused
    )
    {
        var gone = Ended("GONE", FirstDay.AddDays(20));
        AddPrices(gone, "GONE", (FirstDay, 50m), (FirstDay.AddDays(20), 50m));
        _dbContext.Add(
            new StockSplit
            {
                EquityIssuerId = gone.Id,
                EffectiveDate = FirstDay.AddDays(splitAfterDays),
                Numerator = 1m,
                Denominator = 10m,
            }
        );

        var result = await Run([
            Portfolio(FirstReport, _held, gone),
            Portfolio(SecondReport, _held, gone),
        ]);

        result.HasUncertifiedSplitPrices.Should().Be(refused);
        (result.Points.Count == 0).Should().Be(refused);
    }

    // A quarter in which every reported listing had ended would sit in cash, so it stays refused.
    [Fact]
    public async Task RunBacktest_EveryListingOfAQuarterHadEnded_RefusesTheWindow()
    {
        var gone = Ended("GONE", SecondDay.AddDays(-1));
        AddPrices(gone, "GONE", (FirstDay, 50m), (SecondDay.AddDays(-1), 50m));

        var result = await Run([Portfolio(FirstReport, _held), Portfolio(SecondReport, gone)]);

        result.Points.Should().BeEmpty();
        result.Reason.Should().Contain("rebalance");
    }

    // The company kept its listing under a new ticker. The old ticker's evidence is not about it.
    [Fact]
    public async Task RunBacktest_RenamedListingThatTradesOn_IsBought()
    {
        var renamed = EquityIssuerSeed.Create(Ticker: "NEWT", Name: "Renamed");
        _dbContext.Add(renamed);
        AddEvidence(renamed, "OLDT", FirstDay.AddDays(10));
        AddPrices(renamed, "NEWT", (SecondDay, 10m), (End, 14m));

        var result = await Run([Portfolio(SecondReport, _held, renamed)], SecondDay);

        result.Points[^1].PortfolioValue.Should().Be(130m);
        result.Coverage.EndedHoldings.Should().Be(0);
        result.UnresolvedExits.Should().BeNull();
    }

    [Fact]
    public async Task RunBacktest_TickerTakenOverByAnotherCompany_LeavesOutOnlyTheEndedListing()
    {
        var gone = Ended("GONE", FirstDay.AddDays(10));
        AddPrices(gone, "GONE", (FirstDay, 50m), (FirstDay.AddDays(10), 50m));
        var successor = EquityIssuerSeed.Create(Ticker: "GONE", Name: "Took The Ticker");
        _dbContext.Add(successor);
        AddPrices(successor, "GONE", (SecondDay, 10m), (End, 14m));

        var result = await Run([Portfolio(SecondReport, _held, gone, successor)], SecondDay);

        result.Points[^1].PortfolioValue.Should().Be(130m);
        result.Coverage.EndedHoldings.Should().Be(1);
        result.Coverage.AverageLongPercent.Should().Be(66.67m);
    }

    // The cached closes outlive the retirement, so the end must be read on every run.
    [Fact]
    public async Task RunBacktest_EndRecordedAfterTheClosesWereCached_CountsAtOnce()
    {
        var gone = EquityIssuerSeed.Create(Ticker: "GONE", Name: "Gone");
        _dbContext.Add(gone);
        AddPrices(gone, "GONE", (SecondDay.AddDays(-1), 50m));
        var portfolio = Portfolio(SecondReport, _held, gone);
        (await Run([portfolio], SecondDay)).Points[^1].PortfolioValue.Should().Be(110m);

        AddEvidence(gone, "GONE", SecondDay.AddDays(-1));

        (await Run([portfolio], SecondDay)).Points[^1].PortfolioValue.Should().Be(120m);
    }

    // A longer window caches a trade after the shorter one ends, and it must not reach back into it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunBacktest_LaterTradeCachedByALongerWindow_DoesNotChangeTheShorterOne(
        bool longerRunFirst
    )
    {
        var gone = EquityIssuerSeed.Create(Ticker: "GONE", Name: "Gone");
        _dbContext.Add(gone);
        AddPrices(gone, "GONE", (SecondDay.AddDays(-1), 50m), (End, 50m));
        AddPrices(_held, "HELD", (End.AddDays(-1), 12m));
        AddEvidence(gone, "GONE", SecondDay.AddDays(-1));
        var portfolio = Portfolio(SecondReport, _held, gone);

        if (longerRunFirst)
            (await Run([portfolio], SecondDay)).Coverage.EndedHoldings.Should().Be(0);
        var shorter = await Run([portfolio], SecondDay, to: End.AddDays(-1));

        shorter.Points[^1].PortfolioValue.Should().Be(120m);
        shorter.Coverage.EndedHoldings.Should().Be(1);
    }

    // The second listing doubles before it ends: 50% and 66.67% of two different days are not 116.67%.
    [Fact]
    public async Task RunBacktest_ListingsEndOnDifferentDays_WeighsThemTogetherOnOneDay()
    {
        var first = Ended("FIRST", SecondDay.AddDays(5));
        var second = Ended("SECOND", SecondDay.AddDays(10));
        AddPrices(first, "FIRST", (SecondDay, 50m));
        AddPrices(second, "SECOND", (SecondDay, 50m), (SecondDay.AddDays(10), 100m));

        var result = await Run([Portfolio(SecondReport, first, second)], SecondDay);

        result.UnresolvedExits.Holdings.Select(e => e.Percent).Should().Equal(50m, 66.6667m);
        result.UnresolvedExits.MaximumPercent.Should().Be(100m);
    }

    // The rest halves on the day the portfolio is sold, so the carried share peaks just before that sale.
    [Fact]
    public async Task RunBacktest_RestOfThePortfolioFallsOnTheRebalanceDay_CountsTheShareBeforeTheSale()
    {
        var gone = Ended("GONE", FirstDay.AddDays(20));
        var falls = EquityIssuerSeed.Create(Ticker: "FALLS", Name: "Falls");
        _dbContext.Add(falls);
        AddPrices(gone, "GONE", (FirstDay, 50m));
        AddPrices(falls, "FALLS", (FirstDay, 10m), (SecondDay, 5m));

        var result = await Run([
            Portfolio(FirstReport, falls, gone),
            Portfolio(SecondReport, _held),
        ]);

        result.UnresolvedExits.Holdings.Single().Percent.Should().Be(50m);
        result.UnresolvedExits.MaximumPercent.Should().Be(66.67m);
    }

    // A ticker change retires the old line and dates it, exactly like a delisting.
    [Theory]
    [InlineData("recorded rename")]
    [InlineData("same security")]
    public async Task RunBacktest_OldLineOfARenamedCompany_IsNotReportedAsAnEndedListing(
        string proof
    )
    {
        var renamedOn = FirstDay.AddDays(20);
        var issuer = EquityIssuerSeed.Create(Ticker: "NEWT", Name: "Renamed");
        _dbContext.Add(issuer);
        AddPrices(issuer, "NEWT", (renamedOn, 50m), (End, 50m));
        var security =
            proof == "same security"
                ? issuer.Presentation.Listing.Security
                : new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        var old = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = "OLDT",
            MarketCountryCode = "US",
            Active = false,
            DelistedOn = renamedOn,
        };
        _dbContext.Add(old);
        AddPrices(old, "OLDT", (FirstDay, 50m), (renamedOn, 50m));
        AddEvidence(issuer, "OLDT", renamedOn);
        if (proof == "recorded rename")
            _dbContext.Add(
                new EquityIssuerTickerAlias { EquityIssuerId = issuer.Id, Ticker = "OLDT" }
            );
        BacktestQuarterSnapshot Labelled(DateOnly report)
        {
            var portfolio = Portfolio(report, _held, issuer);
            portfolio.Positions[1].ListedTicker = "OLDT";
            return portfolio;
        }

        var result = await Run([Labelled(FirstReport), Labelled(SecondReport)]);

        result.UnresolvedExits.Holdings.Single().RenamedTo.Should().Be("NEWT");
        result
            .UnresolvedExits.Note.Should()
            .Contain("1 held company changed ticker (OLDT to NEWT)")
            .And.NotContain("ended");
        // The old line's last close still buys nothing at the next rebalance.
        result.Points[^1].PortfolioValue.Should().Be(120m);
        result.Coverage.EndedHoldings.Should().Be(0);
        result.Coverage.AverageUnpricedPercent.Should().Be(25m);
    }

    // The benchmark has no price on the requested day, so the first portfolio is bought later.
    [Fact]
    public async Task RunBacktest_StartMovesPastTheEndOfAListing_DoesNotBuyIt()
    {
        var from = FirstDay.AddDays(-10);
        var gone = Ended("GONE", FirstDay.AddDays(-3));
        AddPrices(gone, "GONE", (from, 50m), (FirstDay.AddDays(-3), 50m));
        AddPrices(_held, "HELD", (from, 10m), (FirstDay.AddDays(5), 12m));

        var result = await Run([Portfolio(new DateOnly(2024, 12, 31), _held, gone)], from);

        result.StartDate.Should().Be(FirstDay);
        result.Points[^1].PortfolioValue.Should().Be(120m);
        result.Coverage.EndedHoldings.Should().Be(1);
    }

    [Theory]
    [InlineData(true, null, null, null, null)]
    [InlineData(true, null, 10, 10, 10)]
    [InlineData(true, null, 10, 11, null)]
    [InlineData(false, null, null, 10, null)]
    [InlineData(false, 10, null, 12, 10)]
    [InlineData(false, 10, 14, 9, 14)]
    [InlineData(false, 14, 10, 9, 14)]
    public void VerifiedEnd_TakesOnlyWhatTheRecordsProve(
        bool active,
        int? delistedOn,
        int? evidencedOn,
        int? lastTradedOn,
        int? expected
    )
    {
        static DateOnly? Day(int? day) => day is { } number ? new DateOnly(2025, 6, number) : null;

        BacktestPriceLoader
            .VerifiedEnd(active, Day(delistedOn), Day(evidencedOn), Day(lastTradedOn))
            .Should()
            .Be(Day(expected));
    }

    private EquityIssuer Ended(string ticker, DateOnly on)
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: ticker,
            Active: false,
            DelistedOn: on
        );
        _dbContext.Add(issuer);
        return issuer;
    }

    private void AddEvidence(EquityIssuer issuer, string ticker, DateOnly on) =>
        _dbContext.Add(
            new EquityListingRetirementEvidence
            {
                EquityIssuerId = issuer.Id,
                ListedTicker = ticker,
                DelistedOn = on,
            }
        );

    private async Task<BacktestResult> Run(
        IReadOnlyList<BacktestQuarterSnapshot> portfolios,
        DateOnly? from = null,
        bool allowPartial = false,
        DateOnly? to = null
    )
    {
        await _dbContext.SaveChangesAsync();
        var loader = new BacktestPriceLoader(
            new EquityDailyStockPriceRepository(_dbContext),
            new EquityIssuerRepository(_dbContext),
            new StockSplitRepository(_dbContext),
            _cache
        );
        return await loader.RunBacktest(
            portfolios,
            _benchmark,
            "SPY",
            from ?? FirstDay,
            to ?? End,
            allowPartial
        );
    }

    private static BacktestQuarterSnapshot Portfolio(
        DateOnly reportDate,
        params EquityIssuer[] equallyWeighted
    ) =>
        new()
        {
            ReportDate = reportDate,
            Positions = equallyWeighted
                .Select(stock => new BacktestPosition
                {
                    CommonStockId = stock.Id,
                    Shares = 1_000,
                    Value = 10_000,
                })
                .ToList(),
        };

    private void AddPrices(
        EquityIssuer stock,
        string ticker,
        params (DateOnly Date, decimal Close)[] closes
    ) => AddPrices(NativeListingSeed.ForStock(_dbContext, stock, ticker), ticker, closes);

    private void AddPrices(
        EquityListing listing,
        string sourceTicker,
        params (DateOnly Date, decimal Close)[] closes
    ) =>
        _dbContext.AddRange(
            closes.Select(price => new EquityDailyStockPrice
            {
                Listing = listing,
                SourceTicker = sourceTicker,
                Date = price.Date,
                Open = price.Close,
                High = price.Close,
                Low = price.Close,
                Close = price.Close,
                AdjustedClose = price.Close,
                Volume = 1_000,
            })
        );
}
