using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.Websites;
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
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
        Service(
            new EquiblesApiOptions
            {
                Enabled = true,
                ApiKey = "eq_test",
                Tickers = [.. tickers],
            }
        );

    private EquiblesPriceSyncService Service(
        EquiblesApiOptions options,
        TimeProvider clock = null
    ) =>
        new(
            _api,
            new EquiblesAccountConnectionManager(
                new EquiblesAccountConnectionRepository(DbContext),
                Substitute.For<IEquiblesAccountClient>()
            ),
            new EquiblesPriceSeriesWriter(new EquityDailyStockPriceRepository(DbContext)),
            new EquiblesPriceSeriesRepository(DbContext),
            new EquiblesMarketSyncRepository(DbContext),
            new EquiblesMarketCursorRepository(DbContext),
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
            new IndustryClassificationManager(
                new EquityIssuerRepository(DbContext),
                new IndustryRepository(DbContext),
                new SectorRepository(DbContext)
            ),
            Options.Create(options),
            Options.Create(new WorkerOptions { MinSyncDate = new DateTime(2022, 1, 1) }),
            new ErrorReporter(
                ServiceScopeSubstitute.Create((typeof(ErrorManager), ErrorManager)),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            NullLogger<EquiblesPriceSyncService>(),
            clock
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

    private async Task<EquityListing> SeedVenueListing(
        string ticker,
        string mic,
        string country,
        string currency,
        decimal quoteUnitMultiplier,
        EquityIdentityState identity = EquityIdentityState.Verified
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            MarketCountryCode: country,
            MarketIdentifierCode: mic,
            IdentityState: identity,
            TradingCurrency: currency,
            QuoteUnitMultiplier: quoteUnitMultiplier
        );
        issuer.Presentation.Listing.IdentitySourceUrl = "https://venue.test/listing";
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return issuer.Presentation.Listing;
    }

    private async Task Import(params string[] tickers)
    {
        DbContext.ChangeTracker.Clear();
        await Service(tickers).Import(CancellationToken.None);
    }

    private Task<List<EquityDailyStockPrice>> Stored(EquityListing listing) =>
        DbContext
            .Set<EquityDailyStockPrice>()
            .AsNoTracking()
            .Where(price => price.EquityListingId == listing.Id)
            .OrderBy(price => price.Date)
            .ToListAsync();

    private async Task ImportAt(Clock clock, params string[] tickers)
    {
        DbContext.ChangeTracker.Clear();
        await Service(
                new EquiblesApiOptions
                {
                    Enabled = true,
                    ApiKey = "eq_test",
                    Tickers = [.. tickers],
                },
                clock
            )
            .Import(CancellationToken.None);
    }

    // The install's directory drops the listing, as when its company is delisted.
    private async Task Retire(EquityListing listing, DateOnly delistedOn)
    {
        DbContext.ChangeTracker.Clear();
        var row = await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == listing.Id);
        (row.Active, row.IsDirectoryListed, row.DelistedOn) = (false, false, delistedOn);
        await DbContext.SaveChangesAsync();
    }

    private async Task Return(EquityListing listing)
    {
        DbContext.ChangeTracker.Clear();
        var row = await DbContext.Set<EquityListing>().SingleAsync(row => row.Id == listing.Id);
        (row.Active, row.IsDirectoryListed, row.DelistedOn) = (true, true, null);
        await DbContext.SaveChangesAsync();
    }

    private static EquiblesListingNotice Delisted(string ticker, DateOnly delistedOn) =>
        new()
        {
            Status = "delisted",
            Ticker = ticker,
            DelistedOn = delistedOn,
        };

    private Task<EquiblesPriceSeries> Series(EquityListing listing) =>
        DbContext
            .Set<EquiblesPriceSeries>()
            .AsNoTracking()
            .SingleAsync(series => series.EquityListingId == listing.Id);

    [Fact]
    public async Task A_first_sync_reads_the_whole_history_and_a_later_cycle_spends_one_request()
    {
        var listing = await SeedListing("AAPL");
        _api.Bars["AAPL"] = FakeEquiblesApi.Weekdays(new DateOnly(2022, 1, 3), Today.AddDays(-2));
        var history = _api.Bars["AAPL"].Count;

        await Import("AAPL");

        (await Stored(listing)).Should().HaveCount(history);
        // Three pages of bars back to Worker:MinSyncDate, then the dividends, the splits, the profile and the valuation.
        _api.Calls.Should().Be((history + 499) / 500 + 4);

        _api.Bars["AAPL"].Add(FakeEquiblesApi.Bar(Today.AddDays(-1), 150.12345m));
        // The open session: the store keeps only settled ones.
        _api.Bars["AAPL"].Add(FakeEquiblesApi.Bar(Today, 151m));
        var callsBefore = _api.Calls;

        await Import("AAPL");

        _api.Calls.Should()
            .Be(callsBefore + 1, "the stored history agrees with the account's recent sessions");
        var stored = await Stored(listing);
        stored.Should().HaveCount(history + 1);
        stored[^1].Date.Should().Be(Today.AddDays(-1));
        stored[^1].Close.Should().Be(150.1235m);
        stored.Should().OnlyContain(price => price.SourceTicker == "AAPL");
    }

    // A recorded bar whose exchange closing price lies just above every price traded that day is stored as stated; one
    // whose open lies outside the range, or whose close lies far beyond it, is still left out.
    [Fact]
    public async Task A_close_just_outside_the_traded_range_is_stored_as_the_account_states_it()
    {
        var listing = await SeedListing("AAPL");
        EquiblesDailyBar Recorded(
            int daysAgo,
            decimal open,
            decimal high,
            decimal low,
            decimal close
        ) =>
            new()
            {
                Date = Today.AddDays(-daysAgo),
                Open = open,
                High = high,
                Low = low,
                Close = close,
                AdjustedClose = close,
                Volume = 1_090,
            };
        _api.Bars["AAPL"] =
        [
            Recorded(5, 13.70m, 13.75m, 13.68m, 13.74m),
            Recorded(4, 13.782m, 13.782m, 13.782m, 13.802m),
            Recorded(3, 3.49m, 3.49m, 3.49m, 3.88m),
            Recorded(2, 2.65m, 2.605m, 2.505m, 2.56m),
        ];

        await Import("AAPL");

        (await Stored(listing))
            .Select(price => (price.Date, price.Open, price.High, price.Low, price.Close))
            .Should()
            .Equal(
                (Today.AddDays(-5), 13.70m, 13.75m, 13.68m, 13.74m),
                (Today.AddDays(-4), 13.782m, 13.782m, 13.782m, 13.802m)
            );
    }

    // The account restates history for a split it has applied; the install replaces its series with the restated one
    // and marks the split applied to its stored prices.
    [Fact]
    public async Task A_restated_history_replaces_the_stored_series_and_marks_the_split_applied()
    {
        var listing = await SeedListing("NVDA");
        var bars = FakeEquiblesApi.Weekdays(new DateOnly(2024, 1, 2), Today.AddDays(-1));
        _api.Bars["NVDA"] = bars;
        await Import("NVDA");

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

        await Import("NVDA");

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
    public async Task A_used_up_daily_limit_ends_the_cycle()
    {
        var first = await SeedListing("MSFT");
        var second = await SeedListing("AMZN");
        _api.Bars["MSFT"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 6, 1), Today.AddDays(-1));
        _api.Bars["AMZN"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 6, 1), Today.AddDays(-1));
        // One page of bars, the dividends and the splits use the day up; the next call answers 429.
        _api.Remaining = 3;

        await Import("MSFT", "AMZN");

        _api.Calls.Should().Be(4, "nothing is asked after the limit answers 429");
        var synced = new[] { (await Stored(first)).Count, (await Stored(second)).Count };
        synced.Should().ContainSingle(count => count > 0).And.ContainSingle(count => count == 0);
    }

    // A ticker the account keeps failing for goes to the back of the queue and is reported, and the rest still sync.
    [Fact]
    public async Task A_failing_ticker_is_reported_and_the_others_still_sync()
    {
        var failing = await SeedListing("FAIL");
        var healthy = await SeedListing("GOOD");
        _api.Failing.Add("FAIL");
        _api.Bars["GOOD"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 6, 1), Today.AddDays(-1));

        await Import("FAIL", "GOOD");

        (await Stored(healthy)).Should().NotBeEmpty();
        (await Series(failing))
            .LastSyncedAt.Should()
            .NotBeNull("the next cycle takes the others first");
        var error = await DbContext.Set<Error>().AsNoTracking().SingleAsync();
        error.Source.Should().Be(ErrorSource.EquiblesPriceSync);
        error.Context.Should().Be("Syncing FAIL");
    }

    // A listing renamed in place keeps its row, and the account is asked for the new symbol.
    [Fact]
    public async Task A_renamed_listing_is_synced_under_its_new_symbol()
    {
        var listing = await SeedListing("FB");
        _api.Bars["FB"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 6, 1), Today.AddDays(-2));
        await Import("FB");
        await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == listing.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Ticker, "META"));
        _api.Bars["META"] = [.. _api.Bars["FB"], FakeEquiblesApi.Bar(Today.AddDays(-1), 200m)];
        _api.Requested.Clear();

        await Import("META");

        _api.Requested.Should().OnlyContain(ticker => ticker == "META");
        (await Series(listing)).Ticker.Should().Be("META");
        (await Stored(listing)).Should().HaveCount(_api.Bars["META"].Count);
    }

    // An install switching from another source keeps the sessions it holds from before the account's history, when
    // the oldest session the account serves agrees with the stored close.
    [Fact]
    public async Task Older_stored_sessions_on_the_same_basis_survive_a_whole_fetch()
    {
        var listing = await SeedListing("KO");
        var bars = FakeEquiblesApi.Weekdays(new DateOnly(2021, 1, 4), Today.AddDays(-1));
        DbContext.AddRange(
            bars.Where(bar => bar.Date < new DateOnly(2022, 6, 1))
                .Select(bar => new EquityDailyStockPrice
                {
                    EquityListingId = listing.Id,
                    SourceTicker = "KO",
                    Date = bar.Date,
                    Open = bar.Open,
                    High = bar.High,
                    Low = bar.Low,
                    Close = bar.Close,
                    AdjustedClose = bar.AdjustedClose,
                    Volume = bar.Volume,
                })
        );
        await DbContext.SaveChangesAsync();
        // The account serves only from 2022 on.
        _api.Bars["KO"] = bars.Where(bar => bar.Date >= new DateOnly(2022, 1, 3)).ToList();

        await Import("KO");

        var stored = await Stored(listing);
        stored.First().Date.Should().Be(bars.First().Date);
        stored.Should().HaveCount(bars.Count);
    }

    // A dividend another source captured that the account does not list can never be marked applied here, so it must
    // not send the install into a whole fetch every time its corporate actions are read.
    [Fact]
    public async Task A_pending_dividend_the_account_does_not_list_costs_no_whole_fetch()
    {
        var listing = await SeedListing("PEP");
        _api.Bars["PEP"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 1, 5), Today.AddDays(-1));
        await Import("PEP");
        var issuerId = await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == listing.Id)
            .Select(row => row.Security.EquityIssuerId)
            .SingleAsync();
        await new CashDividendCaptureManager(
            new CashDividendRepository(DbContext),
            new EquityIssuerRepository(DbContext)
        ).CaptureForListing(
            issuerId,
            listing.Id,
            "PEP",
            [
                new CapturedDividend
                {
                    ExDate = new DateOnly(2026, 3, 6),
                    AmountPerShare = 1.42m,
                    Currency = "USD",
                    Source = CashDividendSource.ChartFeed,
                },
            ]
        );
        var fetchedAt = (await Series(listing)).HistoryFetchedAt;
        await DbContext
            .Set<EquiblesPriceSeries>()
            .ExecuteUpdateAsync(update =>
                update.SetProperty(
                    row => row.CorporateActionsCheckedAt,
                    DateTime.UtcNow.AddDays(-8)
                )
            );
        var callsBefore = _api.Calls;

        await Import("PEP");

        _api.Calls.Should()
            .Be(callsBefore + 3, "the recent sessions, then the dividends and the splits");
        (await Series(listing)).HistoryFetchedAt.Should().Be(fetchedAt);
    }

    // The account never confirms a small ratio's restatement, nor, in practice, one still unconfirmed long after its
    // date: the split stays pending as the account treats it, without its listing's corporate actions being read
    // every cycle or the dividends the account serves being held back.
    [Theory]
    [InlineData(3, 2, 10)]
    [InlineData(2, 1, 60)]
    public async Task A_split_the_account_does_not_confirm_holds_back_neither_dividends_nor_requests(
        int numerator,
        int denominator,
        int daysAgo
    )
    {
        var listing = await SeedListing("KMB");
        _api.Bars["KMB"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 1, 5), Today.AddDays(-1));
        _api.Splits["KMB"] =
        [
            new EquiblesSplit
            {
                EffectiveDate = Today.AddDays(-daysAgo),
                Numerator = numerator,
                Denominator = denominator,
                PriceHistoryAdjusted = false,
            },
        ];
        _api.Dividends["KMB"] =
        [
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-5),
                AmountPerShare = 1.26m,
                Currency = "USD",
            },
        ];
        await Import("KMB");
        var callsBefore = _api.Calls;

        await Import("KMB");

        _api.Calls.Should().Be(callsBefore + 1, "only the recent sessions are read");
        var split = await DbContext.Set<StockSplit>().AsNoTracking().SingleAsync();
        split.PriceAdjustmentAppliedTime.Should().BeNull("the account has not confirmed it");
        var dividend = await DbContext.Set<CashDividend>().AsNoTracking().SingleAsync();
        dividend.PriceAdjustmentAppliedTime.Should().NotBeNull();
    }

    // A London line is quoted in pence and the account answers in pounds, so each price is stored in the line's own
    // unit; its dividends are stored as the account declares them, in pounds. The bars keep the listing's own ticker as
    // their source, never a MIC:TICKER key that would read as a bar the exchange's own trade feed wrote.
    [Fact]
    public async Task A_listing_on_another_exchange_is_stored_in_its_quotation_unit()
    {
        var listing = await SeedVenueListing("BP", "XLON", "GB", "GBP", 0.01m);
        _api.Bars["XLON:BP"] =
        [
            FakeEquiblesApi.Bar(Today.AddDays(-2), 4.2345m),
            FakeEquiblesApi.Bar(Today.AddDays(-1), 4.31m),
        ];
        _api.Dividends["XLON:BP"] =
        [
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-20),
                AmountPerShare = 0.0832m,
                Currency = "GBP",
            },
        ];

        await Import("xlon:bp");

        var stored = await Stored(listing);
        stored.Select(bar => bar.Close).Should().Equal(423.45m, 431m);
        stored.Should().OnlyContain(bar => bar.SourceTicker == "BP" && bar.High == bar.Close + 100);
        (await Series(listing)).Ticker.Should().Be("XLON:BP");
        var dividend = await DbContext.Set<CashDividend>().AsNoTracking().SingleAsync();
        (dividend.AmountPerShare, dividend.Currency).Should().Be((0.0832m, "GBP"));
    }

    // The account names each payment's kinds and the capital it returns, and the install stores both; a payment whose
    // kinds this version cannot read, or whose parts do not fit it, is stored unclassified and never dropped.
    [Fact]
    public async Task The_accounts_payment_kinds_are_stored_and_an_unreadable_one_is_left_unclassified()
    {
        var listing = await SeedVenueListing("HGLG11", "BVMF", "BR", "BRL", 1m);
        _api.Bars["BVMF:HGLG11"] = [FakeEquiblesApi.Bar(Today.AddDays(-1), 160m)];
        _api.Dividends["BVMF:HGLG11"] =
        [
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-20),
                AmountPerShare = 2m,
                Currency = "BRL",
                Kinds = ["Income", "Amortization"],
                ReturnOfCapitalPerShare = 1.2m,
            },
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-50),
                AmountPerShare = 0.7m,
                Currency = "BRL",
                Kinds = ["Income", "LiquidationProceeds"],
                ReturnOfCapitalPerShare = 0.1m,
            },
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-80),
                AmountPerShare = 0.5m,
                Currency = "BRL",
                Kinds = ["Amortization"],
                ReturnOfCapitalPerShare = 0.6m,
            },
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-110),
                AmountPerShare = 5m,
                Currency = "BRL",
                Kinds = ["DistributionInShares"],
                ReturnOfCapitalPerShare = 0m,
                InKindPerShare = 5m,
            },
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-140),
                AmountPerShare = 4m,
                Currency = "BRL",
                Kinds = ["DistributionInShares"],
                ReturnOfCapitalPerShare = 0m,
            },
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-170),
                AmountPerShare = 3m,
                Currency = "BRL",
                InKindPerShare = 0m,
            },
        ];

        await Import("bvmf:hglg11");

        var stored = await DbContext
            .Set<CashDividend>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == listing.Id)
            .OrderByDescending(row => row.ExDate)
            .ToListAsync();
        (stored[0].AmountPerShare, stored[0].Kinds, stored[0].ReturnOfCapitalPerShare)
            .Should()
            .Be((2m, CashDividendKinds.Amortization | CashDividendKinds.Income, 1.2m));
        (stored[1].AmountPerShare, stored[1].Kinds, stored[1].ReturnOfCapitalPerShare)
            .Should()
            .Be((0.7m, CashDividendKinds.None, null));
        (stored[2].AmountPerShare, stored[2].Kinds, stored[2].ReturnOfCapitalPerShare)
            .Should()
            .Be((0.5m, CashDividendKinds.None, null));
        (stored[3].Kinds, stored[3].InKindPerShare, stored[3].IncomePerShare)
            .Should()
            .Be((CashDividendKinds.DistributionInShares, 5m, 0m));
        (stored[4].Kinds, stored[4].InKindPerShare, stored[4].IncomePerShare)
            .Should()
            .Be((CashDividendKinds.None, null, 4m));
        (stored[5].Kinds, stored[5].InKindPerShare, stored[5].IncomePerShare)
            .Should()
            .Be((CashDividendKinds.None, 0m, 3m));
    }

    // A payment the account converted keeps its mark, so the install never stores it as a stated amount, and stays out
    // of the applied adjustments the account's restated prices carry; one whose conversion the install cannot read is
    // dropped rather than stored as stated. The stated payment beside it still records the line's dollar denomination.
    [Fact]
    public async Task A_converted_payment_keeps_its_mark_is_never_stamped_applied_and_an_unreadable_one_is_dropped()
    {
        var listing = await SeedListing("ENB");
        _api.Bars["ENB"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 1, 5), Today.AddDays(-1));
        _api.Dividends["ENB"] =
        [
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-20),
                AmountPerShare = 0.690931m,
                Currency = "USD",
                ConvertedFrom = new EquiblesDividendConversion
                {
                    Currency = "CAD",
                    AmountPerShare = 0.97m,
                    Rate = 0.7123m,
                    RateDate = Today.AddDays(-5),
                },
            },
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-50),
                AmountPerShare = 0.69m,
                Currency = "USD",
                ConvertedFrom = new EquiblesDividendConversion
                {
                    Currency = "CAD",
                    AmountPerShare = 0.97m,
                    Rate = 0.7123m,
                },
            },
            new EquiblesDividend
            {
                ExDate = Today.AddDays(-110),
                AmountPerShare = 0.68m,
                Currency = "USD",
            },
        ];

        await Import("ENB");

        var stored = await DbContext
            .Set<CashDividend>()
            .AsNoTracking()
            .OrderByDescending(row => row.ExDate)
            .ToListAsync();
        stored.Select(row => row.ExDate).Should().Equal(Today.AddDays(-20), Today.AddDays(-110));
        (
            stored[0].AmountPerShare,
            stored[0].ConvertedFromCurrency,
            stored[0].ConvertedFromAmountPerShare,
            stored[0].ConversionRate,
            stored[0].ConversionRateDate
        )
            .Should()
            .Be((0.690931m, "CAD", 0.97m, 0.7123m, Today.AddDays(-5)));
        stored[0]
            .PriceAdjustmentAppliedTime.Should()
            .BeNull("no restated price carries a converted payment");
        stored[0].PriceAdjustmentUnservedTime.Should().NotBeNull();
        stored[1].ConvertedFromCurrency.Should().BeNull();
        stored[1].PriceAdjustmentAppliedTime.Should().NotBeNull();
        (
            await DbContext
                .Set<EquityListing>()
                .AsNoTracking()
                .SingleAsync(row => row.Id == listing.Id)
        )
            .TradingCurrency.Should()
            .Be("USD");
    }

    // An unverified listing is not one the account prices.
    [Fact]
    public async Task An_unverified_listing_on_another_exchange_is_not_synced()
    {
        await SeedVenueListing("OR", "XPAR", "FR", "EUR", 1m, EquityIdentityState.Legacy);
        _api.Bars["XPAR:OR"] = FakeEquiblesApi.Weekdays(
            new DateOnly(2026, 1, 5),
            Today.AddDays(-1)
        );

        await Import("XPAR:OR");

        _api.Calls.Should().Be(0);
    }

    // The exchange's own trade feed writes a listing's newest sessions as they settle, and its rounding of a session can
    // differ from the account's by a tick: the feed's row stays as written, the listing keeps its account sync, and no
    // whole history is fetched again for that difference.
    [Fact]
    public async Task A_session_the_exchange_feed_wrote_is_kept_and_the_listing_stays_synced()
    {
        var listing = await SeedVenueListing("MC", "XPAR", "FR", "EUR", 1m);
        _api.Bars["XPAR:MC"] = FakeEquiblesApi.Weekdays(
            new DateOnly(2026, 1, 5),
            Today.AddDays(-1)
        );
        await Import("XPAR:MC");
        var newest = await DbContext
            .Set<EquityDailyStockPrice>()
            .Where(price => price.EquityListingId == listing.Id)
            .OrderByDescending(price => price.Date)
            .FirstAsync();
        newest.SourceTicker = VenuePriceSource.Key("XPAR", "FR0000121014");
        newest.Close += 0.01m;
        newest.AdjustedClose = newest.Close;
        newest.Volume = 7;
        await DbContext.SaveChangesAsync();
        var callsBefore = _api.Calls;

        await Import("XPAR:MC");

        var kept = await DbContext
            .Set<EquityDailyStockPrice>()
            .AsNoTracking()
            .SingleAsync(price => price.EquityListingId == listing.Id && price.Date == newest.Date);
        (kept.SourceTicker, kept.Close, kept.Volume)
            .Should()
            .Be((newest.SourceTicker, newest.Close, 7L));
        _api.Calls.Should().Be(callsBefore + 1, "only the recent sessions are read");
    }

    // A dividend adjusts the sessions before it, and the feed's row of such a session is unadjusted: the account's
    // adjusted row is a restatement, so the whole history is fetched again and every session is on one basis.
    [Fact]
    public async Task An_adjustment_the_feed_row_lacks_restates_the_history()
    {
        var listing = await SeedVenueListing("MC", "XPAR", "FR", "EUR", 1m);
        _api.Bars["XPAR:MC"] = FakeEquiblesApi.Weekdays(
            new DateOnly(2026, 1, 5),
            Today.AddDays(-1)
        );
        await Import("XPAR:MC");
        var newest = await DbContext
            .Set<EquityDailyStockPrice>()
            .Where(price => price.EquityListingId == listing.Id)
            .OrderByDescending(price => price.Date)
            .FirstAsync();
        // The feed has written every session since the account's history was read.
        await DbContext
            .Set<EquityDailyStockPrice>()
            .Where(price => price.EquityListingId == listing.Id)
            .ExecuteUpdateAsync(update =>
                update.SetProperty(
                    price => price.SourceTicker,
                    VenuePriceSource.Key("XPAR", "FR0000121014")
                )
            );
        _api.Bars["XPAR:MC"] = _api.Bars["XPAR:MC"]
            .Select(bar =>
            {
                bar.AdjustedClose = Math.Round(bar.Close * 0.98m, 4);
                return bar;
            })
            .ToList();

        await Import("XPAR:MC");

        var restated = await DbContext
            .Set<EquityDailyStockPrice>()
            .AsNoTracking()
            .SingleAsync(price => price.EquityListingId == listing.Id && price.Date == newest.Date);
        restated.AdjustedClose.Should().Be(Math.Round(newest.Close * 0.98m, 4));
        restated.SourceTicker.Should().Be("MC");
    }

    // The account confirms a split's restatement for US listings only, so a split elsewhere is never waited on: the
    // listing's corporate actions are not read again every cycle for a confirmation that cannot come.
    [Fact]
    public async Task A_split_on_another_exchange_is_not_waited_on()
    {
        var listing = await SeedVenueListing("SIE", "XETR", "DE", "EUR", 1m);
        _api.Bars["XETR:SIE"] = FakeEquiblesApi.Weekdays(
            new DateOnly(2026, 1, 5),
            Today.AddDays(-1)
        );
        _api.Splits["XETR:SIE"] =
        [
            new EquiblesSplit
            {
                EffectiveDate = Today.AddDays(-10),
                Numerator = 2,
                Denominator = 1,
                PriceHistoryAdjusted = false,
            },
        ];
        await Import("XETR:SIE");
        var callsBefore = _api.Calls;

        await Import("XETR:SIE");

        _api.Calls.Should().Be(callsBefore + 1, "only the recent sessions are read");
        (await DbContext.Set<StockSplit>().AsNoTracking().SingleAsync())
            .PriceAdjustmentAppliedTime.Should()
            .BeNull();
        (await Series(listing)).HistoryFetchedAt.Should().NotBeNull();
    }

    // A company listed only outside the US keeps its market value in its listing's currency: the account's local value,
    // never the USD one. One the account values from its US listing answers in USD only, which is no value of this
    // listing's, so none is kept.
    [Fact]
    public async Task A_company_listed_outside_the_us_keeps_its_local_market_value()
    {
        var siemens = await SeedVenueListing("SIE", "XETR", "DE", "EUR", 1m);
        var vodafone = await SeedVenueListing("VOD", "XLON", "GB", "GBP", 0.01m);
        _api.Bars["XETR:SIE"] = [FakeEquiblesApi.Bar(Today.AddDays(-1), 252.6m)];
        _api.Bars["XLON:VOD"] = [FakeEquiblesApi.Bar(Today.AddDays(-1), 1.0395m)];
        _api.Valuations["XETR:SIE"] = new EquiblesValuation
        {
            MarketCap = 228_900_000_000,
            LocalMarketCap = 197_600_000_000,
            MarketCapCurrency = "EUR",
            MarketCapCloseDate = Today.AddDays(-1),
        };
        _api.Valuations["XLON:VOD"] = new EquiblesValuation
        {
            MarketCap = 31_509_350_250,
            MarketCapCloseDate = Today.AddDays(-1),
        };

        await Import("XETR:SIE", "XLON:VOD");

        double Cap(EquityListing listing) =>
            DbContext
                .Set<EquitySecurity>()
                .AsNoTracking()
                .Single(security => security.Id == listing.EquitySecurityId)
                .MarketCapitalization;
        Cap(siemens).Should().BeApproximately(197_600_000_000, 1);
        Cap(vodafone).Should().Be(0);
    }

    // The account's profile names the company's website, which website discovery asks for once the filings and
    // Wikidata name none; it costs no request beyond the monthly profile read.
    [Fact]
    public async Task The_profile_website_is_offered_to_website_discovery()
    {
        var listing = await SeedListing("AAPL");
        _api.Bars["AAPL"] = [FakeEquiblesApi.Bar(Today.AddDays(-1), 230m)];
        _api.Profiles["AAPL"] = new EquiblesStockProfile
        {
            Ticker = "AAPL",
            Website = " https://www.apple.com ",
        };
        await Import("AAPL");
        var issuerId = (
            await DbContext
                .Set<EquityListing>()
                .AsNoTracking()
                .Include(row => row.Security)
                .SingleAsync(row => row.Id == listing.Id)
        )
            .Security
            .EquityIssuerId;

        var found = await new EquiblesAccountWebsiteSource(
            new EquiblesPriceSeriesRepository(DbContext)
        ).FindWebsites(
            [new WebsiteSourceStock(issuerId, "AAPL", "CIK-AAPL")],
            CancellationToken.None
        );

        found.Should().Equal(new Dictionary<Guid, string> { [issuerId] = "https://www.apple.com" });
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

        await Import("TSLA");

        (await Stored(listing)).Should().ContainSingle();
        (await Series(listing))
            .HistoryFetchedAt.Should()
            .BeNull("the next cycle asks for the history again");
    }

    // The account's stock profile files each company under an industry and sector, about monthly.
    [Fact]
    public async Task A_sync_files_the_company_under_the_industry_the_account_profile_names_once_a_month()
    {
        var listing = await SeedListing("AAPL");
        _api.Bars["AAPL"] = FakeEquiblesApi.Weekdays(new DateOnly(2026, 1, 5), Today.AddDays(-1));
        _api.Profiles["AAPL"] = new EquiblesStockProfile
        {
            Ticker = "AAPL",
            Sector = "Technology",
            Industry = "Consumer Electronics",
        };

        await Import("AAPL");
        await Import("AAPL");

        _api.Requested.Count(request => request == "profile:AAPL").Should().Be(1);
        var issuer = await DbContext
            .Set<EquityIssuer>()
            .AsNoTracking()
            .Include(candidate => candidate.Industry)
                .ThenInclude(industry => industry.Sector)
            .SingleAsync(candidate => candidate.Id == listing.Security.EquityIssuerId);
        issuer.Industry.Name.Should().Be("Consumer Electronics");
        issuer.Industry.Sector.Name.Should().Be("Technology");
    }

    // The account's market value is read about monthly; between reads it moves with each new close, as the shares it
    // stands for stay the same.
    [Fact]
    public async Task The_company_market_value_follows_each_new_close_from_the_account_share_base()
    {
        var listing = await SeedListing("AAPL");
        var bars = FakeEquiblesApi.Weekdays(new DateOnly(2026, 1, 5), Today.AddDays(-2));
        _api.Bars["AAPL"] = bars;
        var valuedOn = bars[^3];
        _api.Valuations["AAPL"] = new EquiblesValuation
        {
            MarketCap = 1_000_000 * (double)valuedOn.Close,
            MarketCapCloseDate = valuedOn.Date,
        };
        await Import("AAPL");
        var marketCap = () =>
            DbContext
                .Set<EquitySecurity>()
                .AsNoTracking()
                .Where(security => security.Id == listing.EquitySecurityId)
                .Select(security => security.MarketCapitalization)
                .SingleAsync();

        (await marketCap()).Should().BeApproximately(1_000_000 * (double)bars[^1].Close, 0.01);

        _api.Bars["AAPL"].Add(FakeEquiblesApi.Bar(Today.AddDays(-1), 250m));
        await Import("AAPL");

        (await marketCap()).Should().BeApproximately(250_000_000, 0.01);
        _api.Requested.Count(request => request == "valuation:AAPL").Should().Be(1);
    }

    // A split restates the whole stored series between valuation reads; the value scales from the restated close of its
    // own session, so it stays the company's value rather than halving with the price.
    [Fact]
    public async Task A_split_between_valuation_reads_leaves_the_company_market_value_unchanged()
    {
        var listing = await SeedListing("AAPL");
        var bars = FakeEquiblesApi.Weekdays(new DateOnly(2026, 1, 5), Today.AddDays(-2));
        _api.Bars["AAPL"] = bars;
        _api.Valuations["AAPL"] = new EquiblesValuation
        {
            MarketCap = 1_000_000 * (double)bars[^3].Close,
            MarketCapCloseDate = bars[^3].Date,
        };
        await Import("AAPL");

        _api.Bars["AAPL"] = bars.Select(bar => FakeEquiblesApi.Bar(bar.Date, bar.Close / 2))
            .ToList();
        await Import("AAPL");

        (await Stored(listing)).Last().Close.Should().Be(bars[^1].Close / 2);
        DbContext
            .Set<EquitySecurity>()
            .AsNoTracking()
            .Single(security => security.Id == listing.EquitySecurityId)
            .MarketCapitalization.Should()
            .BeApproximately(1_000_000 * (double)bars[^1].Close, 0.01);
    }

    // A Wednesday noon weeks back, so each session the whole-market tests serve is settled however their clock moves.
    private static readonly DateTimeOffset WednesdayNoon = WeeksBackWednesday();

    private static DateTimeOffset WeeksBackWednesday()
    {
        var day = Today.AddDays(-21);
        while (day.DayOfWeek != DayOfWeek.Wednesday)
            day = day.AddDays(-1);
        return new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }

    private static readonly DateOnly Wednesday = DateOnly.FromDateTime(WednesdayNoon.UtcDateTime);
    private static readonly DateOnly Tuesday = Wednesday.AddDays(-1);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private async Task ImportWholeMarket(
        Clock clock,
        int budget = 20_000,
        string[] countries = null,
        params string[] tickers
    )
    {
        DbContext.ChangeTracker.Clear();
        await Service(
                new EquiblesApiOptions
                {
                    Enabled = true,
                    ApiKey = "eq_test",
                    WholeMarket = true,
                    WholeMarketDailyRequests = budget,
                    WholeMarketCountries = [.. countries ?? []],
                    Tickers = [.. tickers],
                },
                clock
            )
            .Import(CancellationToken.None);
    }

    private List<string> RequestedSince(int before) => _api.Requested.Skip(before).ToList();

    [Fact]
    public async Task Whole_market_fetches_each_listing_once_then_reads_new_sessions_from_the_market_file()
    {
        var clock = new Clock(WednesdayNoon);
        var aaa = await SeedListing("AAA");
        var bbb = await SeedListing("BBB");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        _api.Bars["BBB"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);

        await ImportWholeMarket(clock);

        (await Stored(aaa)).Last().Date.Should().Be(Tuesday);
        (await Stored(bbb)).Last().Date.Should().Be(Tuesday);
        _api.Requested.Should()
            .NotContain(request => request.StartsWith("adjustments:"), "the day is not over");

        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday, 150m));
        _api.Bars["BBB"].Add(FakeEquiblesApi.Bar(Wednesday, 160m));
        clock.Now = WednesdayNoon.AddDays(1);
        var before = _api.Requested.Count;

        await ImportWholeMarket(clock);

        RequestedSince(before)
            .Should()
            .Equal(
                $"adjustments:{Wednesday:yyyy-MM-dd}",
                $"bulk:{Tuesday:yyyy-MM-dd}",
                $"bulk:{Wednesday:yyyy-MM-dd}"
            );
        (await Stored(aaa)).Last().Close.Should().Be(150m);
        (await Stored(bbb)).Last().Close.Should().Be(160m);
    }

    // A dividend captured late adjusts only the sessions before its weeks-old ex-date, which no re-read of the last
    // session shows: the account's list of adjustments flags the series, and it is fetched whole before any listing
    // never fetched.
    [Fact]
    public async Task A_series_the_account_lists_as_adjusted_is_fetched_whole_first()
    {
        var clock = new Clock(WednesdayNoon);
        var aaa = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock);

        await SeedListing("CCC");
        _api.Bars["CCC"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Wednesday);
        var exDate = Wednesday.AddDays(-30);
        while (exDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            exDate = exDate.AddDays(1);
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Wednesday);
        foreach (var bar in _api.Bars["AAA"].Where(bar => bar.Date < exDate))
            bar.AdjustedClose = bar.Close - 0.5m;
        var dividend = new EquiblesDividend
        {
            ExDate = exDate,
            AmountPerShare = 0.5m,
            Currency = "USD",
        };
        _api.Dividends["AAA"] = [dividend];
        _api.Adjustments[Wednesday] =
        [
            new EquiblesPriceAdjustment { Ticker = "AAA", Dividends = [dividend] },
        ];
        clock.Now = WednesdayNoon.AddDays(1);
        var before = _api.Requested.Count;

        await ImportWholeMarket(clock);

        var tickers = RequestedSince(before).Where(request => !request.Contains(':')).ToList();
        tickers.IndexOf("AAA").Should().BeLessThan(tickers.IndexOf("CCC"));
        (await Stored(aaa))
            .Select(price => price.AdjustedClose)
            .Should()
            .Equal(_api.Bars["AAA"].Select(bar => bar.AdjustedClose));
        (await Series(aaa)).RestatedAt.Should().BeNull();
    }

    // An adjustment is dated before its restated prices commit, so a series fetched just after the day ended may still
    // hold the old basis.
    [Fact]
    public async Task A_series_fetched_in_the_hour_after_an_adjusted_day_is_fetched_again()
    {
        var clock = new Clock(WednesdayNoon);
        var aaa = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock);
        var series = await DbContext.Set<EquiblesPriceSeries>().SingleAsync();
        series.HistoryFetchedAt = Wednesday
            .AddDays(1)
            .ToDateTime(new TimeOnly(0, 30), DateTimeKind.Utc);
        await DbContext.SaveChangesAsync();

        _api.Adjustments[Wednesday] = [new EquiblesPriceAdjustment { Ticker = "AAA" }];
        clock.Now = WednesdayNoon.AddDays(1);
        var before = _api.Requested.Count;

        await ImportWholeMarket(clock);

        RequestedSince(before).Should().Contain("AAA");
        (await Series(aaa)).RestatedAt.Should().BeNull();
    }

    // A split the account holds for review restates its series before it is listed as an adjustment: the re-read last
    // session disagrees with the stored bar, so the series is fetched whole rather than extended on the new basis.
    [Fact]
    public async Task A_stored_session_the_account_restated_flags_its_series_before_a_new_session_extends_it()
    {
        var clock = new Clock(WednesdayNoon);
        var aaa = await SeedListing("AAA");
        var bbb = await SeedListing("BBB");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        _api.Bars["BBB"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock);

        _api.Bars["AAA"] = FakeEquiblesApi
            .Weekdays(Wednesday.AddDays(-60), Wednesday)
            .Select(bar => FakeEquiblesApi.Bar(bar.Date, bar.Close / 2))
            .ToList();
        _api.Bars["BBB"].Add(FakeEquiblesApi.Bar(Wednesday, 160m));
        clock.Now = WednesdayNoon.AddDays(1);

        await ImportWholeMarket(clock);

        (await Stored(aaa))
            .Select(price => price.Close)
            .Should()
            .Equal(_api.Bars["AAA"].Select(bar => bar.Close));
        (await Series(aaa)).RestatedAt.Should().BeNull();
        (await Stored(bbb)).Last().Close.Should().Be(160m);
    }

    // A market named beside the US is mirrored as the US is: each listing's history once, then each new session from
    // that market's daily file, stored in the listing's quotation unit. A row in another currency than the listing
    // trades in is no price of that listing.
    [Fact]
    public async Task A_named_market_is_mirrored_from_its_daily_file()
    {
        var clock = new Clock(WednesdayNoon);
        var aaa = await SeedListing("AAA");
        var vod = await SeedVenueListing("VOD", "XLON", "GB", "GBP", 0.01m);
        var bp = await SeedVenueListing("BP", "XLON", "GB", "GBP", 0.01m);
        _api.Venues["XLON:VOD"] = ("GB", "GBP");
        _api.Venues["XLON:BP"] = ("GB", "USD");
        foreach (var symbol in new[] { "AAA", "XLON:VOD", "XLON:BP" })
            _api.Bars[symbol] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock, countries: ["gb"]);
        (await Stored(vod)).Last().Date.Should().Be(Tuesday);

        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday, 150m));
        _api.Bars["XLON:VOD"].Add(FakeEquiblesApi.Bar(Wednesday, 1.0395m));
        _api.Bars["XLON:BP"].Add(FakeEquiblesApi.Bar(Wednesday, 4.31m));
        clock.Now = WednesdayNoon.AddDays(1);
        var before = _api.Requested.Count;

        await ImportWholeMarket(clock, countries: ["GB"]);

        RequestedSince(before)
            .Should()
            .Contain([$"adjustments:GB:{Wednesday:yyyy-MM-dd}", $"bulk:GB:{Wednesday:yyyy-MM-dd}"])
            .And.NotContain(request => request == "XLON:VOD", "no listing's history is read again");
        (await Stored(aaa)).Last().Close.Should().Be(150m);
        var newest = (await Stored(vod)).Last();
        (newest.Date, newest.Close, newest.SourceTicker).Should().Be((Wednesday, 103.95m, "VOD"));
        (await Stored(bp)).Last().Date.Should().Be(Tuesday);
        (
            await DbContext
                .Set<EquiblesMarketCursor>()
                .AsNoTracking()
                .OrderBy(cursor => cursor.Market)
                .Select(cursor => new { cursor.Market, cursor.BarsReadThrough })
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo([
                new { Market = "GB", BarsReadThrough = (DateOnly?)Wednesday },
                new { Market = "US", BarsReadThrough = (DateOnly?)Wednesday },
            ]);
    }

    // A Xetra close can land two days after its session, after that session's file was read: a market's last sessions
    // are read again before its new ones, so the late bar is stored.
    [Fact]
    public async Task A_bar_that_lands_after_its_market_file_was_read_is_stored()
    {
        var clock = new Clock(WednesdayNoon);
        var sie = await SeedVenueListing("SIE", "XETR", "DE", "EUR", 1m);
        _api.Venues["XETR:SIE"] = ("DE", "EUR");
        _api.Bars["XETR:SIE"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock, countries: ["DE"]);
        clock.Now = WednesdayNoon.AddDays(1);
        await ImportWholeMarket(clock, countries: ["DE"]);
        _api.Bars["XETR:SIE"].Add(FakeEquiblesApi.Bar(Wednesday.AddDays(1), 250.3m));
        clock.Now = WednesdayNoon.AddDays(2);
        await ImportWholeMarket(clock, countries: ["DE"]);
        (await Stored(sie))
            .Select(price => price.Date)
            .Should()
            .NotContain(Wednesday, "Wednesday's close has not landed");

        _api.Bars["XETR:SIE"].Add(FakeEquiblesApi.Bar(Wednesday, 252.6m));
        _api.Bars["XETR:SIE"].Add(FakeEquiblesApi.Bar(Wednesday.AddDays(2), 251.1m));
        clock.Now = WednesdayNoon.AddDays(5);

        await ImportWholeMarket(clock, countries: ["DE"]);

        (await Stored(sie))
            .TakeLast(3)
            .Select(price => (price.Date, price.Close))
            .Should()
            .Equal(
                (Wednesday, 252.6m),
                (Wednesday.AddDays(1), 250.3m),
                (Wednesday.AddDays(2), 251.1m)
            );
    }

    // The exchange's own trade feed wrote a session the market file is read again for, a tick away from the account's:
    // the feed's row stays as written and its listing is not fetched whole again.
    [Fact]
    public async Task A_session_the_exchange_feed_wrote_survives_its_market_file_read_again()
    {
        var clock = new Clock(WednesdayNoon);
        var mc = await SeedVenueListing("MC", "XPAR", "FR", "EUR", 1m);
        _api.Venues["XPAR:MC"] = ("FR", "EUR");
        _api.Bars["XPAR:MC"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock, countries: ["FR"]);
        var tuesday = await DbContext
            .Set<EquityDailyStockPrice>()
            .SingleAsync(price => price.EquityListingId == mc.Id && price.Date == Tuesday);
        tuesday.SourceTicker = VenuePriceSource.Key("XPAR", "FR0000121014");
        tuesday.Close += 0.01m;
        tuesday.AdjustedClose = tuesday.Close;
        tuesday.Volume = 7;
        await DbContext.SaveChangesAsync();
        _api.Bars["XPAR:MC"].Add(FakeEquiblesApi.Bar(Wednesday, 400.95m));
        clock.Now = WednesdayNoon.AddDays(1);

        await ImportWholeMarket(clock, countries: ["FR"]);

        var kept = await DbContext
            .Set<EquityDailyStockPrice>()
            .AsNoTracking()
            .SingleAsync(price => price.EquityListingId == mc.Id && price.Date == Tuesday);
        (kept.SourceTicker, kept.Close, kept.Volume)
            .Should()
            .Be((tuesday.SourceTicker, tuesday.Close, 7L));
        (await Series(mc)).RestatedAt.Should().BeNull();
        (await Stored(mc)).Last().Close.Should().Be(400.95m);
    }

    // A market's monthly refresh takes a thirtieth of its own listings a day, less its own fetches of the last day: a
    // newly named market's first fetches leave a US listing due its refresh.
    [Fact]
    public async Task A_newly_named_markets_first_fetches_leave_the_us_its_refreshes()
    {
        var clock = new Clock(WednesdayNoon);
        var aaa = await SeedListing("AAA");
        await SeedVenueListing("VOD", "XLON", "GB", "GBP", 0.01m);
        await SeedVenueListing("BP", "XLON", "GB", "GBP", 0.01m);
        _api.Venues["XLON:VOD"] = ("GB", "GBP");
        _api.Venues["XLON:BP"] = ("GB", "GBP");
        foreach (var symbol in new[] { "AAA", "XLON:VOD", "XLON:BP" })
            _api.Bars[symbol] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock, countries: ["GB"]);
        clock.Now = WednesdayNoon.AddDays(31);
        var now = clock.Now.UtcDateTime;
        foreach (var series in await DbContext.Set<EquiblesPriceSeries>().ToListAsync())
        {
            var gb = series.EquityListingId != aaa.Id;
            (series.HistoryFetchedAt, series.LastSyncedAt, series.CorporateActionsCheckedAt) = gb
                ? (now.AddHours(-2), now.AddHours(-2), now.AddHours(-2))
                : (WednesdayNoon.UtcDateTime, now.AddDays(-2), now.AddDays(-1));
        }
        await DbContext.SaveChangesAsync();
        var before = _api.Requested.Count;

        await ImportWholeMarket(clock, countries: ["GB"]);

        RequestedSince(before).Should().Contain("AAA");
        (await Series(aaa)).HistoryFetchedAt.Should().Be(now);
    }

    // A listing trades on after its last sync and then leaves the install's directory: one read takes its last sessions
    // from the account's answer for the retired listing, and the listing is not read again.
    [Fact]
    public async Task A_listing_that_leaves_the_directory_gets_its_last_sessions_once()
    {
        var clock = new Clock(WednesdayNoon);
        var listing = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportAt(clock, "AAA");
        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday, 150m));
        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday.AddDays(1), 151m));
        await Retire(listing, Wednesday.AddDays(1));
        _api.Notices["AAA"] = Delisted("AAA", Wednesday.AddDays(1));
        clock.Now = WednesdayNoon.AddDays(2);

        await ImportAt(clock, "AAA");

        (await Stored(listing))
            .TakeLast(2)
            .Select(price => (price.Date, price.Close))
            .Should()
            .Equal((Wednesday, 150m), (Wednesday.AddDays(1), 151m));
        (await Series(listing)).RetiredReadAt.Should().NotBeNull();
        clock.Now = WednesdayNoon.AddDays(5);
        var before = _api.Requested.Count;
        await ImportAt(clock, "AAA");
        RequestedSince(before).Should().NotContain("AAA");

        // Back in the directory and gone again, the listing gets another last read.
        await Return(listing);
        _api.Notices.Remove("AAA");
        clock.Now = WednesdayNoon.AddDays(6);
        await ImportAt(clock, "AAA");
        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday.AddDays(7), 152m));
        await Retire(listing, Wednesday.AddDays(7));
        _api.Notices["AAA"] = Delisted("AAA", Wednesday.AddDays(7));
        clock.Now = WednesdayNoon.AddDays(8);
        await ImportAt(clock, "AAA");
        (await Stored(listing)).Last().Close.Should().Be(152m);
    }

    // The account still prices the ticker as trading, here another company that listed under it after the listing's
    // last session: nothing is written, the ticker is asked again the next day, and no more once the listing's newest
    // session is a month old.
    [Fact]
    public async Task A_retired_ticker_the_account_still_trades_is_not_written()
    {
        var clock = new Clock(WednesdayNoon);
        var listing = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportAt(clock, "AAA");
        var stored = (await Stored(listing)).Select(price => (price.Date, price.Close)).ToList();
        await Retire(listing, Wednesday);
        _api.Bars["AAA"] = [FakeEquiblesApi.Bar(Wednesday.AddDays(1), 5m)];
        clock.Now = WednesdayNoon.AddDays(2);

        var before = _api.Requested.Count;
        await ImportAt(clock, "AAA");
        clock.Now = WednesdayNoon.AddDays(2).AddHours(6);
        await ImportAt(clock, "AAA");
        clock.Now = WednesdayNoon.AddDays(3);
        await ImportAt(clock, "AAA");

        RequestedSince(before).Count(request => request == "AAA").Should().Be(2, "once a day");
        (await Stored(listing)).Select(price => (price.Date, price.Close)).Should().Equal(stored);
        (await Series(listing)).RetiredReadAt.Should().BeNull();
        clock.Now = WednesdayNoon.AddDays(32);
        before = _api.Requested.Count;
        await ImportAt(clock, "AAA");
        RequestedSince(before).Should().NotContain("AAA");
    }

    // The account names the ticker retired before it has stored the listing's last session: the read is made again
    // the next day, and done once that session is stored.
    [Fact]
    public async Task A_retired_listings_last_session_is_waited_for()
    {
        var clock = new Clock(WednesdayNoon);
        var listing = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportAt(clock, "AAA");
        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday, 150m));
        await Retire(listing, Wednesday.AddDays(1));
        _api.Notices["AAA"] = Delisted("AAA", Wednesday.AddDays(1));
        clock.Now = WednesdayNoon.AddDays(2);
        await ImportAt(clock, "AAA");
        (await Series(listing)).RetiredReadAt.Should().BeNull();

        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday.AddDays(1), 151m));
        clock.Now = WednesdayNoon.AddDays(3);
        await ImportAt(clock, "AAA");

        (await Stored(listing)).Last().Close.Should().Be(151m);
        (await Series(listing)).RetiredReadAt.Should().NotBeNull();
    }

    // Another company takes the ticker at the account between the price read and the dividend read: its dividends are
    // not the retired listing's, so nothing is written, the last session included, and the read is made again the
    // next day.
    [Fact]
    public async Task A_retired_listings_actions_are_written_only_from_its_own_answers()
    {
        var clock = new Clock(WednesdayNoon);
        var listing = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportAt(clock, "AAA");
        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday, 150m));
        await Retire(listing, Wednesday);
        _api.Notices["AAA"] = Delisted("AAA", Wednesday);
        _api.Dividends["AAA"] =
        [
            new EquiblesDividend
            {
                ExDate = Wednesday.AddDays(1),
                AmountPerShare = 9.99m,
                Currency = "USD",
            },
        ];
        _api.AfterPriceHistory = ticker => _api.Notices.Remove(ticker);
        clock.Now = WednesdayNoon.AddDays(2);

        await ImportAt(clock, "AAA");

        (await DbContext.Set<CashDividend>().AsNoTracking().CountAsync()).Should().Be(0);
        (await Stored(listing)).Last().Date.Should().Be(Tuesday);
        (await Series(listing)).RetiredReadAt.Should().BeNull();
    }

    // The account names what became of a retired US ticker only, so a listing elsewhere is not read after it leaves.
    [Fact]
    public async Task A_listing_elsewhere_is_not_read_after_it_leaves_the_directory()
    {
        var clock = new Clock(WednesdayNoon);
        var listing = await SeedVenueListing("SIE", "XETR", "DE", "EUR", 1m);
        _api.Bars["XETR:SIE"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportAt(clock, "XETR:SIE");
        await Retire(listing, Wednesday);
        clock.Now = WednesdayNoon.AddDays(2);

        var before = _api.Requested.Count;
        await ImportAt(clock, "XETR:SIE");

        RequestedSince(before).Should().BeEmpty();
    }

    // The account restated the retired listing's history (a split on its last day), so it is read whole, and replaces
    // the stored series only when every page is still the retired listing's own; the split is captured with it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_restated_retired_history_is_replaced_only_from_the_retired_listings_own_pages(
        bool everyPageRetired
    )
    {
        var clock = new Clock(WednesdayNoon);
        var listing = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(new DateOnly(2022, 1, 3), Tuesday);
        await ImportAt(clock, "AAA");
        await Retire(listing, Wednesday);
        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday, 150m));
        foreach (var bar in _api.Bars["AAA"])
            bar.AdjustedClose = bar.Close - 1m;
        _api.Splits["AAA"] =
        [
            new EquiblesSplit
            {
                EffectiveDate = Wednesday,
                Numerator = 1,
                Denominator = 10,
                PriceHistoryAdjusted = true,
            },
        ];
        _api.Notices["AAA"] = Delisted("AAA", Wednesday);
        var answered = 0;
        // The second page of the whole read already answers for a company that took the ticker.
        if (!everyPageRetired)
            _api.AfterPriceHistory = ticker =>
            {
                if (++answered == 2)
                    _api.Notices.Remove(ticker);
            };
        clock.Now = WednesdayNoon.AddDays(2);

        await ImportAt(clock, "AAA");

        var stored = await Stored(listing);
        if (everyPageRetired)
        {
            stored.Should().OnlyContain(price => price.AdjustedClose == price.Close - 1m);
            stored[^1].Date.Should().Be(Wednesday);
            (await Series(listing)).RetiredReadAt.Should().NotBeNull();
            (await DbContext.Set<StockSplit>().AsNoTracking().SingleAsync())
                .PriceAdjustmentAppliedTime.Should()
                .NotBeNull("the stored closes carry the split");
        }
        else
        {
            stored.Should().OnlyContain(price => price.AdjustedClose == price.Close);
            stored[^1].Date.Should().Be(Tuesday);
            (await Series(listing)).RetiredReadAt.Should().BeNull();
        }
    }

    // In whole-market mode a listing out of the directory is no longer in the market file's list; its last read comes
    // after the day's upkeep.
    [Fact]
    public async Task Whole_market_reads_a_listing_that_left_the_directory_once_more()
    {
        var clock = new Clock(WednesdayNoon);
        var listing = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock);
        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday, 150m));
        await Retire(listing, Wednesday);
        _api.Notices["AAA"] = Delisted("AAA", Wednesday);
        clock.Now = WednesdayNoon.AddDays(2);

        await ImportWholeMarket(clock);

        (await Stored(listing)).Last().Close.Should().Be(150m);
        (await Series(listing)).RetiredReadAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Whole_market_skips_staged_markets_that_need_other_session_rules()
    {
        var clock = new Clock(WednesdayNoon);
        var us = await SeedListing("AAA");
        var saudi = await SeedVenueListing("1120", "XSAU", "SA", "SAR", 1m);
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        _api.Venues["XSAU:1120"] = ("SA", "SAR");
        _api.Bars["XSAU:1120"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);

        await ImportWholeMarket(clock, countries: ["SA", "QA", "KW", "AE"]);

        (await Stored(us)).Last().Date.Should().Be(Tuesday);
        (await Stored(saudi)).Should().BeEmpty();
        _api.Requested.Should().NotContain(request => request.StartsWith("bulk:SA:"));
        _api.Requested.Should().NotContain("XSAU:1120");
    }

    // A market the account does not serve is skipped for the cycle; the US and the other markets still sync.
    [Fact]
    public async Task A_market_the_account_does_not_serve_leaves_the_us_to_sync()
    {
        var clock = new Clock(WednesdayNoon);
        var aaa = await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        _api.UnservedMarkets.Add("ZZ");
        await ImportWholeMarket(clock, countries: ["ZZ"]);

        _api.Bars["AAA"].Add(FakeEquiblesApi.Bar(Wednesday, 150m));
        clock.Now = WednesdayNoon.AddDays(1);

        await ImportWholeMarket(clock, countries: ["ZZ"]);

        (await Stored(aaa)).Last().Close.Should().Be(150m);
    }

    // A market named for the first time costs a whole history per listing, so its first fetches come after the day's US
    // upkeep, here a US listing's weekly corporate-actions read.
    [Fact]
    public async Task A_newly_named_markets_first_fetches_wait_for_the_us_upkeep()
    {
        var clock = new Clock(WednesdayNoon);
        await SeedListing("AAA");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        await ImportWholeMarket(clock);

        await SeedVenueListing("VOD", "XLON", "GB", "GBP", 0.01m);
        _api.Venues["XLON:VOD"] = ("GB", "GBP");
        _api.Bars["XLON:VOD"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        clock.Now = WednesdayNoon.AddDays(8);
        var before = _api.Requested.Count;

        await ImportWholeMarket(clock, countries: ["GB"]);

        var reads = RequestedSince(before)
            .Where(request => !request.StartsWith("bulk:") && !request.StartsWith("adjustments:"))
            .ToList();
        reads.IndexOf("AAA").Should().BeGreaterThanOrEqualTo(0);
        reads.IndexOf("AAA").Should().BeLessThan(reads.IndexOf("XLON:VOD"));
    }

    // The account's own API and AI assistant use share its daily limit, so a first sync of every listing spreads over
    // days, and a restarted worker keeps the day's count.
    [Fact]
    public async Task Whole_market_stops_at_its_daily_budget_and_resumes_the_next_day()
    {
        var clock = new Clock(WednesdayNoon);
        foreach (var ticker in new[] { "AAA", "BBB", "CCC" })
        {
            await SeedListing(ticker);
            _api.Bars[ticker] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        }
        DbContext.Add(
            new EquiblesMarketCursor
            {
                Market = "US",
                BarsReadThrough = Tuesday,
                AdjustmentsReadThrough = Wednesday,
            }
        );
        await DbContext.SaveChangesAsync();
        var fetched = () =>
            DbContext
                .Set<EquiblesPriceSeries>()
                .AsNoTracking()
                .CountAsync(series => series.HistoryFetchedAt != null);

        await ImportWholeMarket(clock, budget: 9);
        await ImportWholeMarket(clock, budget: 9);

        (await fetched()).Should().Be(1);

        clock.Now = WednesdayNoon.AddDays(1);
        await ImportWholeMarket(clock, budget: 9);

        (await fetched()).Should().Be(2);
    }

    // A first whole-market day fetches thousands of histories in one cycle; keeping each stored bar tracked would grow
    // memory and every save's cost with each listing.
    [Fact]
    public async Task Whole_market_keeps_no_more_than_one_listing_of_bars_tracked()
    {
        var clock = new Clock(WednesdayNoon);
        foreach (var ticker in new[] { "AAA", "BBB", "CCC" })
        {
            await SeedListing(ticker);
            _api.Bars[ticker] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        }

        await ImportWholeMarket(clock);

        DbContext
            .Set<EquityDailyStockPrice>()
            .AsNoTracking()
            .Count()
            .Should()
            .Be(3 * _api.Bars["AAA"].Count);
        DbContext
            .ChangeTracker.Entries<EquityDailyStockPrice>()
            .Count()
            .Should()
            .BeLessThanOrEqualTo(_api.Bars["AAA"].Count);
    }

    [Fact]
    public async Task Whole_market_syncs_the_tickers_when_the_plan_has_no_market_file()
    {
        var clock = new Clock(WednesdayNoon);
        var aaa = await SeedListing("AAA");
        var bbb = await SeedListing("BBB");
        _api.Bars["AAA"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        _api.Bars["BBB"] = FakeEquiblesApi.Weekdays(Wednesday.AddDays(-60), Tuesday);
        _api.MarketRefused = true;

        await ImportWholeMarket(clock, tickers: "AAA");

        (await Stored(aaa)).Should().NotBeEmpty();
        (await Stored(bbb)).Should().BeEmpty();
    }
}
