using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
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

public class CloneBacktestToolsCalendarDaysTests
{
    [Fact]
    public async Task GetInstitutionCloneBacktest_WindowWithWeekends_CountsCalendarDays()
    {
        await using var db = NewDb();
        var reportDate = new DateOnly(2025, 12, 31);
        // A Monday after the holder's rebalance date, so the window opens on a traded day.
        var from = new DateOnly(2026, 2, 23);
        var to = from.AddDays(13);
        var holder = new InstitutionalHolder { Cik = "0001067983", Name = "CLONE CAPITAL" };
        var held = EquityIssuerSeed.Create(Ticker: "HELD", Name: "Held Co", Cik: "1");
        var spy = EquityIssuerSeed.Create(Ticker: "SPY", Name: "SPDR S&P 500 ETF", Cik: "884394");
        db.AddRange(holder, held, spy);
        db.Add(
            new InstitutionalHolding
            {
                InstitutionalHolderId = holder.Id,
                EquityIssuerId = held.Id,
                FilingType = FilingType.Form13F,
                ReportDate = reportDate,
                FilingDate = from,
                Shares = 1_000,
                Value = 100_000,
            }
        );
        // Bars on weekdays only, as an exchange prints them.
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            AddPrice(db, held, "HELD", date);
            AddPrice(db, spy, "SPY", date);
        }
        await db.SaveChangesAsync();

        var stockRepo = new EquityIssuerRepository(db);
        var holderRepo = new InstitutionalHolderRepository(db);
        using var priceCache = new BacktestPriceSeriesCache();
        var holdingRepo = new InstitutionalHoldingRepository(db);
        var priceLoader = new BacktestPriceLoader(
            new EquityDailyStockPriceRepository(db),
            stockRepo,
            new StockSplitRepository(db),
            priceCache
        );
        var tools = new CloneBacktestTools(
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

        var output = await tools.GetInstitutionCloneBacktest(
            holder.Cik,
            fromDate: from.ToString("yyyy-MM-dd"),
            toDate: to.ToString("yyyy-MM-dd")
        );

        output.Should().Contain(" 14 calendar days simulated.");
    }

    private static void AddPrice(
        EquiblesFinancialDbContext db,
        EquityIssuer stock,
        string ticker,
        DateOnly date
    ) =>
        db.Add(
            new EquityDailyStockPrice
            {
                Listing = NativeListingSeed.ForStock(db, stock, ticker),
                SourceTicker = ticker,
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
            .UseInMemoryDatabase($"clone-backtest-days-{Guid.NewGuid()}")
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
