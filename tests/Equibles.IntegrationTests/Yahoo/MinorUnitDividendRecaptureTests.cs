using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.EquityMarkets.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Yahoo.Contracts;
using Equibles.Integrations.Yahoo.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Worker;
using Equibles.Yahoo.Data.Models;
using Equibles.Yahoo.HostedService.Configuration;
using Equibles.Yahoo.HostedService.Services;
using Equibles.Yahoo.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Yahoo;

[Collection(ParadeDbCollection.Name)]
public class MinorUnitDividendRecaptureTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly ExDate = new(2025, 7, 3);
    private readonly IYahooFinanceClient _client = Substitute.For<IYahooFinanceClient>();

    private YahooPriceImportService Service()
    {
        var issuers = new EquityIssuerRepository(DbContext);
        var splits = new StockSplitRepository(DbContext);
        var dividends = new CashDividendRepository(DbContext);
        var scope = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), issuers),
            (
                typeof(EquityMarketRegistrationRepository),
                new EquityMarketRegistrationRepository(DbContext)
            ),
            (typeof(EquityListingRepository), new EquityListingRepository(DbContext)),
            (
                typeof(EquityDailyStockPriceRepository),
                new EquityDailyStockPriceRepository(DbContext)
            ),
            (typeof(StockSplitRepository), splits),
            (typeof(CashDividendRepository), dividends),
            (typeof(StockSplitCaptureManager), new StockSplitCaptureManager(splits, issuers)),
            (
                typeof(CashDividendCaptureManager),
                new CashDividendCaptureManager(dividends, issuers)
            ),
            (
                typeof(CorporateActionPriceReconciliationManager),
                new CorporateActionPriceReconciliationManager(
                    splits,
                    dividends,
                    issuers,
                    new CorporateActionPriceReconciliationCursorRepository(DbContext)
                )
            )
        );
        return new(
            scope,
            Substitute.For<ILogger<YahooPriceImportService>>(),
            _client,
            new TickerMapService(scope),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions { MinSyncDate = new(2025, 7, 1) }),
            Options.Create(new YahooPriceScraperOptions())
        );
    }

    private async Task<EquityListing> SeedLondon(string ticker, string isin, decimal adjustedClose)
    {
        var listing = new EquityListing
        {
            Security = new EquitySecurity
            {
                Issuer = new EquityIssuer { Name = ticker + " plc" },
                Isin = isin,
                SecurityType = EquitySecurityKind.OrdinaryShare,
            },
            Ticker = ticker,
            MarketCountryCode = "GB",
            MarketIdentifierCode = "XLON",
            TradingCurrency = "GBP",
            QuoteUnitMultiplier = 0.01m,
            IdentityState = EquityIdentityState.Verified,
            IdentitySourceUrl = "https://www.londonstockexchange.com/stock/" + ticker,
        };
        DbContext.Add(listing);
        DbContext.Add(
            new EquityDailyStockPrice
            {
                Listing = listing,
                SourceTicker = ticker,
                Date = new(2025, 7, 1),
                Open = 550,
                High = 550,
                Low = 550,
                Close = 550,
                AdjustedClose = adjustedClose,
                Volume = 100,
            }
        );
        await DbContext.SaveChangesAsync();
        return listing;
    }

    private static YahooChartData PenceChart(string symbol) =>
        new()
        {
            SourceIdentity = new()
            {
                Symbol = symbol,
                Currency = "GBp",
                ExchangeCode = "LSE",
                ExchangeName = "LSE",
                InstrumentType = "EQUITY",
                ExchangeTimeZone = "Europe/London",
            },
            Prices =
            [
                Bar(new(2025, 7, 1), 550, 543.38m),
                Bar(new(2025, 7, 2), 552, 545.38m),
                Bar(ExDate, 546, 546),
            ],
            Dividends = [new CashDividendEvent { Date = ExDate, Amount = 6.6190977m }],
        };

    private static HistoricalPrice Bar(DateOnly date, decimal close, decimal adjustedClose) =>
        new()
        {
            Date = date,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            AdjustedClose = adjustedClose,
            Volume = 100,
        };

    [Fact]
    public async Task RecaptureMinorUnitDividends_PenceListingWithAdjustedBars_StoresTheHistoryInPounds()
    {
        var payer = await SeedLondon("BP", "GB0007980591", adjustedClose: 543.38m);
        await SeedLondon("OCDO", "GB00B3MBS747", adjustedClose: 550);
        _client
            .GetChart("BP.L", Arg.Any<DateOnly>(), Arg.Any<DateOnly>())
            .Returns(PenceChart("BP.L"));
        var service = Service();

        var attempted = await service.RecaptureMinorUnitDividends([], 10, CancellationToken.None);

        attempted.Should().Equal(payer.Id);
        await _client.DidNotReceive().GetChart("OCDO.L", Arg.Any<DateOnly>(), Arg.Any<DateOnly>());
        await using var read = Fixture.CreateDbContext();
        var dividend = await read.Set<CashDividend>().SingleAsync();
        dividend.EquityListingId.Should().Be(payer.Id);
        dividend.ExDate.Should().Be(ExDate);
        dividend.Currency.Should().Be("GBP");
        dividend.AmountPerShare.Should().Be(0.066190977m);
        dividend.PriceAdjustmentAppliedTime.Should().NotBeNull();
        (await service.RecaptureMinorUnitDividends([], 10, CancellationToken.None))
            .Should()
            .BeEmpty();
    }
}
