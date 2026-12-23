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
/// the filer's stored score, which exists for one window and one benchmark only.
/// </summary>
public class CloneBacktestToolsLastConfirmedTests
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
        var holder = new InstitutionalHolder { Cik = "0001067983", Name = "CLONE CAPITAL" };
        var held = EquityIssuerSeed.Create(Ticker: "HELD", Name: "Held Co", Cik: "1");
        var spy = EquityIssuerSeed.Create(Ticker: "SPY", Name: "SPDR S&P 500 ETF", Cik: "884394");
        db.AddRange(holder, held, spy);
        for (
            var date = new DateOnly(Today.Year - 4, 9, 30);
            date.AddDays(45) < Today;
            date = date.AddMonths(3)
        )
            db.Add(
                new InstitutionalHolding
                {
                    InstitutionalHolderId = holder.Id,
                    EquityIssuerId = held.Id,
                    FilingType = FilingType.Form13F,
                    ReportDate = date,
                    FilingDate = date.AddDays(41),
                    Shares = 1_000,
                    Value = 100_000,
                }
            );
        foreach (var stock in new[] { held, spy })
        {
            AddPrice(db, stock, Today.AddYears(-windowYears).AddDays(-5));
            AddPrice(db, stock, Today.AddDays(-1));
        }
        db.Add(
            new StockSplit
            {
                EquityIssuerId = held.Id,
                EquityListingId = held.Presentation.EquityListingId,
                PriceSeriesTicker = "HELD",
                EffectiveDate = Today.AddDays(-1),
                Numerator = 2m,
                Denominator = 1m,
            }
        );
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
            .UseInMemoryDatabase($"clone-backtest-last-confirmed-{Guid.NewGuid()}")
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
