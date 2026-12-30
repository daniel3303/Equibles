using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Mcp.Tools;
using Equibles.Holdings.Repositories;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Equibles.UnitTests.Holdings;

/// <summary>
/// A new split refuses the backtest until the price history confirms it. The answer then carries
/// the filer's stored score, which exists for one window and one benchmark only. A split of a
/// trace of the portfolio refuses nothing: the answer names what its figures leave out. It also
/// states the holdings whose listing ended while the clone held them.
/// </summary>
public class CloneBacktestToolsSplitTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    [Theory]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public async Task GetInstitutionCloneBacktest_RefusedByASplit_AddsTheStoredScoreOfThatWindow(
        int windowYears,
        bool scored
    )
    {
        await using var db = NewDb();
        var holder = SeedFiler(db, windowYears, ("HELD", 100_000));
        var score = new FundScore
        {
            InstitutionalHolderId = holder.Id,
            WindowYears = 3,
            BenchmarkTicker = "SPY",
            WindowStart = Today.AddDays(-2).AddYears(-3),
            WindowEnd = Today.AddDays(-2),
            PortfolioTotalReturnPercent = 52.3m,
            BenchmarkTotalReturnPercent = 61m,
        };
        db.Add(score);
        await db.SaveChangesAsync();
        using var priceCache = new BacktestPriceSeriesCache();

        var output = await Tools(db, priceCache)
            .GetInstitutionCloneBacktest(holder.Cik, windowYears: windowYears);

        output.Should().Contain("Could not backtest CLONE CAPITAL").And.Contain("split of HELD");
        var line =
            $"Last confirmed: price return +52.3% from {score.WindowStart:yyyy-MM-dd} to {score.WindowEnd:yyyy-MM-dd} (SPY +61.0%).";
        output.Contains(line).Should().Be(scored);
    }

    [Fact]
    public async Task GetInstitutionCloneBacktest_SplitOfATraceOfThePortfolio_NamesItAboveTheFiguresAndMarksEachOne()
    {
        await using var db = NewDb();
        var holder = SeedFiler(db, windowYears: 3, ("HELD", 400), ("LARGE", 999_600));
        await db.SaveChangesAsync();
        using var priceCache = new BacktestPriceSeriesCache();

        var output = await Tools(db, priceCache).GetInstitutionCloneBacktest(holder.Cik);

        output
            .Should()
            .MatchRegex(
                @"at most 0\.04% of the portfolio, because its stock split is not confirmed in our price history\. Not used in rankings\.\s+\| Strategy \|"
            )
            .And.Contain("Partial: leaves out HELD,")
            .And.MatchRegex(
                @"\| Cloned portfolio \(partial\) \| \S+% \(partial\) \| \S+% \(partial\) \| \S+% \(partial\) \|\s+\| SPY \| \S+% \| \S+% \| \S+% \|"
            )
            .And.MatchRegex(@"Alpha vs benchmark \(price return\): \S+% \(partial\)\.")
            .And.Contain("The holdings named above as left out are not tracked either.");
    }

    [Fact]
    public async Task GetInstitutionCloneBacktest_ListingEndedWhileHeld_StatesCountAndWeight()
    {
        await using var db = NewDb();
        var holder = SeedFiler(
            db,
            windowYears: 3,
            splits: false,
            ("GONE", 500_000),
            ("HELD", 500_000)
        );
        var endedOn = Today.AddDays(-100);
        var gone = db.ChangeTracker.Entries<EquityListing>().Single(e => e.Entity.Ticker == "GONE");
        gone.Entity.Active = false;
        gone.Entity.DelistedOn = endedOn;
        await db.SaveChangesAsync();
        using var priceCache = new BacktestPriceSeriesCache();

        var output = await Tools(db, priceCache).GetInstitutionCloneBacktest(holder.Cik);

        output
            .Should()
            .Contain(
                "Unresolved exits: 1 listing ended while the clone held it (GONE). At most 50.00% of the clone's value on any one day"
            )
            .And.Contain("no sale, payout or loss is assumed")
            .And.MatchRegex($@"\| GONE \| {endedOn:yyyy-MM-dd} \| \S+ \| \S+ \| 50\.00% \|")
            .And.Contain("Of these, 1 holding(s)")
            .And.Contain("were not bought because their listing had ended before the rebalance.");
    }

    private static InstitutionalHolder SeedFiler(
        EquiblesFinancialDbContext db,
        int windowYears,
        params (string Ticker, long Value)[] holdings
    ) => SeedFiler(db, windowYears, splits: true, holdings);

    /// <summary>
    /// A filer that reports the same holdings every quarter. With <paramref name="splits"/> the first
    /// of them split yesterday, and nothing confirmed that yet.
    /// </summary>
    private static InstitutionalHolder SeedFiler(
        EquiblesFinancialDbContext db,
        int windowYears,
        bool splits,
        params (string Ticker, long Value)[] holdings
    )
    {
        var holder = new InstitutionalHolder { Cik = "0001067983", Name = "CLONE CAPITAL" };
        var spy = EquityIssuerSeed.Create(Ticker: "SPY", Name: "SPDR S&P 500 ETF", Cik: "884394");
        db.AddRange(holder, spy);
        var stocks = holdings
            .Select(held => EquityIssuerSeed.Create(Ticker: held.Ticker, Name: held.Ticker))
            .ToList();
        db.AddRange(stocks);
        for (
            var date = new DateOnly(Today.Year - 4, 9, 30);
            date.AddDays(45) < Today;
            date = date.AddMonths(3)
        )
            db.AddRange(
                stocks.Zip(
                    holdings,
                    (stock, held) =>
                        new InstitutionalHolding
                        {
                            InstitutionalHolderId = holder.Id,
                            EquityIssuerId = stock.Id,
                            FilingType = FilingType.Form13F,
                            ReportDate = date,
                            FilingDate = date.AddDays(41),
                            Shares = 1_000,
                            Value = held.Value,
                        }
                )
            );
        foreach (var stock in stocks.Append(spy))
        {
            AddPrice(db, stock, Today.AddYears(-windowYears).AddDays(-5));
            AddPrice(db, stock, Today.AddDays(-1));
        }
        if (!splits)
            return holder;
        db.Add(
            new StockSplit
            {
                EquityIssuerId = stocks[0].Id,
                EquityListingId = stocks[0].Presentation.EquityListingId,
                PriceSeriesTicker = holdings[0].Ticker,
                EffectiveDate = Today.AddDays(-1),
                Numerator = 2m,
                Denominator = 1m,
            }
        );
        return holder;
    }

    private static CloneBacktestTools Tools(
        EquiblesFinancialDbContext db,
        BacktestPriceSeriesCache priceCache
    )
    {
        var holderRepo = new InstitutionalHolderRepository(db);
        var holdingRepo = new InstitutionalHoldingRepository(db);
        var stockRepo = new EquityIssuerRepository(db);
        var priceLoader = new BacktestPriceLoader(
            new EquityDailyStockPriceRepository(db),
            stockRepo,
            new StockSplitRepository(db),
            priceCache
        );
        return new CloneBacktestTools(
            new HoldingsCloneBacktestProvider(holderRepo, holdingRepo, stockRepo, priceLoader),
            new FundScoringManager(
                holdingRepo,
                stockRepo,
                priceLoader,
                new FundScoreRepository(db)
            ),
            holderRepo,
            new ErrorManager(new ErrorRepository(db)),
            NullLogger<CloneBacktestTools>.Instance
        );
    }

    private static void AddPrice(
        EquiblesFinancialDbContext db,
        EquityIssuer stock,
        DateOnly date
    ) =>
        db.Add(
            new EquityDailyStockPrice
            {
                Listing = NativeListingSeed.ForStock(db, stock, stock.Presentation.Listing.Ticker),
                SourceTicker = stock.Presentation.Listing.Ticker,
                Date = date,
                Open = 100m,
                High = 100m,
                Low = 100m,
                Close = 100m,
                AdjustedClose = 100m,
                Volume = 1_000,
            }
        );

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase($"clone-backtest-splits-{Guid.NewGuid()}")
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new HoldingsModuleConfiguration(),
                new PricesModuleConfiguration(),
            }
        );
    }
}
