using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.EquiblesApi.BusinessLogic;
using Equibles.EquiblesApi.Data.Models;
using Equibles.EquiblesApi.HostedService.Services;
using Equibles.EquiblesApi.Repositories;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Yahoo.Data.Models;
using Equibles.Yahoo.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.EquiblesApi;

// A self-hosted install mirroring its watchlist's daily bars and splits from its Equibles account, on Postgres so the
// stored precision, the unique (listing, date) index and the bulk replace all run as in production.
[Collection(ParadeDbCollection.Name)]
public class EquiblesPriceSyncServiceTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly FakeEquiblesApi _api = new();

    private EquiblesPriceSyncService Service(params string[] tickers) =>
        new(
            _api,
            new EquiblesAccountConnectionManager(
                new EquiblesAccountConnectionRepository(DbContext),
                Substitute.For<IEquiblesAccountClient>()
            ),
            new EquiblesPriceSeriesWriter(new EquityDailyStockPriceRepository(DbContext)),
            new EquiblesPriceSeriesRepository(DbContext),
            new EquityListingRepository(DbContext),
            new EquityDailyStockPriceRepository(DbContext),
            new CashDividendCaptureManager(
                new CashDividendRepository(DbContext),
                new EquityIssuerRepository(DbContext)
            ),
            new StockSplitCaptureManager(
                new StockSplitRepository(DbContext),
                new EquityIssuerRepository(DbContext)
            ),
            new CorporateActionPriceReconciliationManager(
                new StockSplitRepository(DbContext),
                new CashDividendRepository(DbContext),
                new EquityIssuerRepository(DbContext),
                new CorporateActionPriceReconciliationCursorRepository(DbContext)
            ),
            Options.Create(
                new EquiblesApiOptions
                {
                    Enabled = true,
                    ApiKey = "eq_test",
                    Tickers = [.. tickers],
                }
            ),
            Options.Create(new WorkerOptions { MinSyncDate = new DateTime(2022, 1, 1) }),
            NullLogger<EquiblesPriceSyncService>()
        );

    private async Task<EquityListing> SeedListing(string ticker)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            Cik: $"CIK-{ticker}"
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return issuer.Presentation.Listing;
    }

    private Task<List<EquityDailyStockPrice>> Stored(EquityListing listing) =>
        DbContext
            .Set<EquityDailyStockPrice>()
            .AsNoTracking()
            .Where(price => price.EquityListingId == listing.Id)
            .OrderBy(price => price.Date)
            .ToListAsync();

    [Fact]
    public async Task A_first_sync_reads_the_whole_history_and_a_later_cycle_spends_one_request()
    {
        var listing = await SeedListing("AAPL");
        _api.Bars["AAPL"] = FakeEquiblesApi.Weekdays(new DateOnly(2022, 1, 3), Today.AddDays(-1));
        var history = _api.Bars["AAPL"].Count;

        await Service("AAPL").Import(CancellationToken.None);

        (await Stored(listing)).Should().HaveCount(history);
        // Three pages of bars back to Worker:MinSyncDate, then the dividends and the splits.
        _api.Calls.Should().Be((history + 499) / 500 + 2);

        _api.Bars["AAPL"]
            .Add(
                new EquiblesDailyBar
                {
                    Date = Today,
                    Open = 150m,
                    High = 151m,
                    Low = 149m,
                    Close = 150.12345m,
                    AdjustedClose = 150.12345m,
                    Volume = 2_000_000,
                }
            );
        var callsBefore = _api.Calls;
        DbContext.ChangeTracker.Clear();

        await Service("AAPL").Import(CancellationToken.None);

        _api.Calls.Should()
            .Be(callsBefore + 1, "the stored history agrees with the account's recent sessions");
        var stored = await Stored(listing);
        stored.Should().HaveCount(history + 1);
        stored[^1].Close.Should().Be(150.1235m);
        stored.Should().OnlyContain(price => price.SourceTicker == "AAPL");
    }

    // The account restates history for a split it has applied; the install replaces its series with the restated one
    // and marks the split applied to its stored prices.
    [Fact]
    public async Task A_restated_history_replaces_the_stored_series_and_marks_the_split_applied()
    {
        var listing = await SeedListing("NVDA");
        var bars = FakeEquiblesApi.Weekdays(new DateOnly(2024, 1, 2), Today.AddDays(-1));
        _api.Bars["NVDA"] = bars;
        await Service("NVDA").Import(CancellationToken.None);

        var splitDate = bars[^5].Date;
        _api.Bars["NVDA"] = bars.Select(bar =>
                bar.Date >= splitDate
                    ? bar
                    : new EquiblesDailyBar
                    {
                        Date = bar.Date,
                        Open = bar.Open / 2,
                        High = bar.High / 2,
                        Low = bar.Low / 2,
                        Close = bar.Close / 2,
                        AdjustedClose = bar.AdjustedClose / 2,
                        Volume = bar.Volume * 2,
                    }
            )
            .ToList();
        _api.Splits["NVDA"] =
        [
            new EquiblesSplit
            {
                EffectiveDate = splitDate,
                Numerator = 2,
                Denominator = 1,
                PriceHistoryAdjusted = true,
            },
        ];
        DbContext.ChangeTracker.Clear();

        await Service("NVDA").Import(CancellationToken.None);

        var stored = await Stored(listing);
        stored.Should().HaveCount(bars.Count);
        stored
            .First()
            .Close.Should()
            .Be(Math.Round(bars.First().Close / 2, 4, MidpointRounding.AwayFromZero));
        stored
            .Single(price => price.Date == splitDate)
            .Close.Should()
            .Be(bars.Single(bar => bar.Date == splitDate).Close);
        var split = await DbContext.Set<StockSplit>().AsNoTracking().SingleAsync();
        split.Source.Should().Be(StockSplitSource.EquiblesApi);
        split
            .PriceAdjustmentAppliedTime.Should()
            .NotBeNull("the stored closes now carry the split");
    }

    [Fact]
    public async Task A_cycle_stops_while_the_requests_kept_for_the_account_remain()
    {
        var first = await SeedListing("MSFT");
        var second = await SeedListing("AMZN");
        _api.Bars["MSFT"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 6, 1), Today.AddDays(-1));
        _api.Bars["AMZN"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 6, 1), Today.AddDays(-1));
        // One page of bars, the dividends and the splits leave exactly the default reserve of ten.
        _api.Remaining = 13;

        await Service("MSFT", "AMZN").Import(CancellationToken.None);

        _api.Calls.Should().Be(3);
        var synced = new[] { (await Stored(first)).Count, (await Stored(second)).Count };
        synced.Should().ContainSingle(count => count > 0).And.ContainSingle(count => count == 0);
    }

    // An install switching from another source keeps the bars it holds until the account serves a history.
    [Fact]
    public async Task An_empty_answer_keeps_the_stored_history()
    {
        var listing = await SeedListing("TSLA");
        DbContext.Add(
            new EquityDailyStockPrice
            {
                EquityListingId = listing.Id,
                SourceTicker = "TSLA",
                Date = Today.AddDays(-3),
                Open = 10m,
                High = 11m,
                Low = 9m,
                Close = 10m,
                AdjustedClose = 10m,
                Volume = 100,
            }
        );
        await DbContext.SaveChangesAsync();

        await Service("TSLA").Import(CancellationToken.None);

        (await Stored(listing)).Should().ContainSingle();
        (await DbContext.Set<EquiblesPriceSeries>().AsNoTracking().SingleAsync())
            .HistoryFetchedAt.Should()
            .BeNull("the next cycle asks for the history again");
    }
}
