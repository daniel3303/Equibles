using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.EquiblesApi.BusinessLogic;
using Equibles.EquiblesApi.Data.Models;
using Equibles.EquiblesApi.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.EquiblesApi;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;
using Equibles.Prices.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.EquiblesApi.HostedService.Services;

// Mirrors the daily bars, dividends and splits of the install's watchlist, or of every US listing it holds, from its
// Equibles account. Each call spends requests of the account's daily limit, so a cycle stops while QuotaReserve
// requests remain and the least recently synced listings go first next time.
[Service]
public class EquiblesPriceSyncService : IImporter
{
    // Sessions re-read behind the newest stored bar, so a late revision of a recent session is taken.
    private const int RecentOverlapDays = 10;

    private static readonly TimeSpan CorporateActionsInterval = TimeSpan.FromDays(7);
    private static readonly TimeSpan FullRefreshInterval = TimeSpan.FromDays(30);

    // The account confirms a split's restatement only for a material ratio (CertifiedSplitBasis), and normally within
    // days of its effective date.
    private const int SplitConfirmationWindowDays = 30;

    // A US session's market file is complete from about 00:05 New York time the next day, and the account answers a
    // day's price adjustments from 01:00 UTC the next day; an earlier read still spends its request.
    private static readonly TimeSpan MarketDayCompleteAfter = TimeSpan.FromHours(6);
    private static readonly TimeSpan AdjustmentsCompleteAfter = TimeSpan.FromHours(1);

    // Sessions behind the last complete one a first whole-market cycle reads, so a listing synced as a watchlist
    // before loses no session.
    private const int FirstMarketDays = 7;

    // What whole-market work is expected to cost against the daily budget: a US market file about 14 requests (another
    // market's one for each 1,000 of its listings, plus one), a whole history four pages plus its dividends, splits,
    // profile and valuation, a corporate-actions read two.
    private const int MarketDayCost = 15;
    private const int FullSyncCost = 8;
    private const int ActionsReadCost = 2;

    // The stored sessions read again before a market's new ones. A US file is complete by the next morning; another
    // market's bars can land two days after their session (a Xetra close does), so its last three sessions are read again.
    private const int UsSessionsReadAgain = 1;
    private const int VenueSessionsReadAgain = 3;

    private const string UnitedStates = "US";

    // A listing that left the install's directory is read for its last sessions while its newest stored session is
    // this recent, at most once a day until the account's answer is the retired listing's own.
    private const int RetiredReadWindowDays = 30;

    // A retired listing's last read is its bars and its dividends and splits.
    private const int RetiredReadCost = 1 + ActionsReadCost;

    // The account can name a ticker retired before it has stored the listing's last session; the read waits this long
    // past the delisting date for that session.
    private const int RetiredLastSessionWaitDays = 5;

    private readonly IEquiblesApiClient _apiClient;
    private readonly EquiblesAccountConnectionManager _connectionManager;
    private readonly EquiblesPriceSeriesWriter _seriesWriter;
    private readonly EquiblesPriceSeriesRepository _seriesRepository;
    private readonly EquiblesMarketSyncRepository _marketSyncRepository;
    private readonly EquiblesMarketCursorRepository _marketCursorRepository;
    private readonly EquityListingRepository _listingRepository;
    private readonly EquityDailyStockPriceRepository _priceRepository;
    private readonly CashDividendCaptureManager _dividendCapture;
    private readonly StockSplitCaptureManager _splitCapture;
    private readonly CorporateActionPriceReconciliationManager _reconciliation;
    private readonly IndustryClassificationManager _classification;
    private readonly EquiblesApiOptions _options;
    private readonly WorkerOptions _workerOptions;
    private readonly ErrorReporter _errorReporter;
    private readonly ILogger<EquiblesPriceSyncService> _logger;
    private readonly TimeProvider _clock;

    // The client's spend already added to the market sync's daily count.
    private int _countedRequests;

    public EquiblesPriceSyncService(
        IEquiblesApiClient apiClient,
        EquiblesAccountConnectionManager connectionManager,
        EquiblesPriceSeriesWriter seriesWriter,
        EquiblesPriceSeriesRepository seriesRepository,
        EquiblesMarketSyncRepository marketSyncRepository,
        EquiblesMarketCursorRepository marketCursorRepository,
        EquityListingRepository listingRepository,
        EquityDailyStockPriceRepository priceRepository,
        CashDividendCaptureManager dividendCapture,
        StockSplitCaptureManager splitCapture,
        CorporateActionPriceReconciliationManager reconciliation,
        IndustryClassificationManager classification,
        IOptions<EquiblesApiOptions> options,
        IOptions<WorkerOptions> workerOptions,
        ErrorReporter errorReporter,
        ILogger<EquiblesPriceSyncService> logger,
        TimeProvider clock = null
    )
    {
        _apiClient = apiClient;
        _connectionManager = connectionManager;
        _seriesWriter = seriesWriter;
        _seriesRepository = seriesRepository;
        _marketSyncRepository = marketSyncRepository;
        _marketCursorRepository = marketCursorRepository;
        _listingRepository = listingRepository;
        _priceRepository = priceRepository;
        _dividendCapture = dividendCapture;
        _splitCapture = splitCapture;
        _reconciliation = reconciliation;
        _classification = classification;
        _options = options.Value;
        _workerOptions = workerOptions.Value;
        _errorReporter = errorReporter;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        await ImportSeries(cancellationToken);
        await _seriesRepository.RefreshMarketCaps(cancellationToken);
    }

    private async Task ImportSeries(CancellationToken cancellationToken)
    {
        if (await Credential(cancellationToken) == null)
        {
            _logger.LogInformation(
                "Equibles price sync is idle: set EquiblesApi:ApiKey or connect an Equibles account on the Status page"
            );
            return;
        }

        if (_options.WholeMarket && await ImportWholeMarket(cancellationToken))
            return;

        var tickers = Watchlist();
        if (tickers.Count == 0)
        {
            _logger.LogWarning(
                "Equibles price sync is idle: name the tickers to sync in EquiblesApi:Tickers (or Worker:TickersToSync)"
            );
            return;
        }

        var watched = await EnsureSeries(tickers, cancellationToken);
        var awaitingSplits = await ListingsAwaitingSplits(watched, cancellationToken);
        foreach (var series in watched.OrderBy(series => series.LastSyncedAt ?? DateTime.MinValue))
        {
            var awaiting = awaitingSplits.Contains(series.EquityListingId);
            if (
                !await SyncGuarded(
                    series,
                    credential => Sync(credential, series, awaiting, cancellationToken),
                    cancellationToken
                )
            )
                return;
        }
        foreach (var series in await RetiredSeries(cancellationToken))
        {
            if (
                !await SyncGuarded(
                    series,
                    credential => ReadRetired(credential, series, cancellationToken),
                    cancellationToken
                )
            )
                return;
        }
    }

    // Runs one listing's work. False stops the cycle: the daily limit is spent or the account refused the credential.
    private async Task<bool> SyncGuarded(
        EquiblesPriceSeries series,
        Func<string, Task> work,
        CancellationToken cancellationToken
    )
    {
        // Read per ticker: a long first sync can outlive an access token, which this refreshes.
        var credential = await Credential(cancellationToken);
        if (credential == null)
            return false;
        try
        {
            await work(credential);
            return true;
        }
        catch (EquiblesApiException exception) when (exception.IsQuotaExhausted)
        {
            LogPaused(exception);
            return false;
        }
        catch (EquiblesApiException exception) when (exception.StatusCode == 404)
        {
            _logger.LogWarning(
                "Equibles has no prices for {Ticker}: {Message}",
                series.Ticker,
                exception.Message
            );
            series.LastSyncedAt = Now();
            await _seriesRepository.SaveChanges();
            return true;
        }
        catch (EquiblesApiException exception)
            when (exception.IsCredentialRejected && string.IsNullOrEmpty(_options.ApiKey))
        {
            await ForgetAccessToken(exception, cancellationToken);
            return false;
        }
        catch (Exception exception) when (IsTransient(exception, cancellationToken))
        {
            // A ticker that keeps failing goes to the back of the queue, so it neither holds up the others nor
            // spends the daily limit on every retry of the cycle.
            await _errorReporter.Report(
                ErrorSource.EquiblesPriceSync,
                $"Syncing {series.Ticker}",
                exception
            );
            series.LastSyncedAt = Now();
            await _seriesRepository.SaveChanges();
            return true;
        }
    }

    private void LogPaused(EquiblesApiException exception) =>
        _logger.LogInformation(
            "Equibles price sync paused until {ResetsAt:u}: {Message}",
            exception.ResetsAt,
            exception.Message
        );

    // An access token can be revoked before it expires; the next cycle refreshes, and a refused refresh shows the
    // account page's "connect again" message.
    private async Task ForgetAccessToken(
        EquiblesApiException exception,
        CancellationToken cancellationToken
    )
    {
        await _connectionManager.ForgetAccessToken(cancellationToken);
        _logger.LogWarning(
            "Equibles rejected this install's access token: {Message}",
            exception.Message
        );
    }

    private static bool IsTransient(Exception exception, CancellationToken cancellationToken) =>
        exception is EquiblesApiException { IsCredentialRejected: false } or HttpRequestException
        || exception is TaskCanceledException && !cancellationToken.IsCancellationRequested;

    // Mirrors every US listing of the install. The market file brings each new session, the account's price
    // adjustments name the series it restated, and a listing's history is fetched whole when it is new, restated or
    // due its rolling refresh, within a daily budget. False when the account's plan has no market file, so the
    // install syncs its tickers instead.
    private async Task<bool> ImportWholeMarket(CancellationToken cancellationToken)
    {
        var credential = await Credential(cancellationToken);
        if (credential == null)
            return true;
        var markets = WholeMarkets();
        var watched = await EnsureSeries(null, cancellationToken, markets);
        var bySymbol = watched.ToDictionary(series => series.Ticker, StringComparer.Ordinal);
        var sync = await MarketSync(cancellationToken);
        var cursors = await MarketCursors(markets, cancellationToken);
        // The planning list stays detached and each unit of work (a day's adjustments, a market file, a listing) runs in
        // a cleared change tracker: a cycle of thousands of whole fetches would otherwise keep every stored bar tracked.
        _seriesRepository.ClearChangeTracker();
        try
        {
            foreach (var cursor in cursors)
            {
                var inMarket = watched
                    .Where(series => series.Listing.MarketCountryCode == cursor.Market)
                    .ToList();
                try
                {
                    await ReadAdjustments(
                        credential,
                        sync,
                        cursor,
                        inMarket,
                        bySymbol,
                        cancellationToken
                    );
                    await ReadMarketDays(
                        credential,
                        sync,
                        cursor,
                        inMarket.Count,
                        bySymbol,
                        cancellationToken
                    );
                }
                // A market the account does not serve leaves the others to sync.
                catch (EquiblesApiException exception) when (exception.StatusCode is 400 or 404)
                {
                    _logger.LogWarning(
                        "Equibles whole-market sync skips market {Market}: {Message}",
                        cursor.Market,
                        exception.Message
                    );
                    await SaveSpent(sync);
                }
            }
        }
        catch (EquiblesApiException exception) when (exception.StatusCode == 403)
        {
            _logger.LogWarning(
                "Equibles whole-market sync needs the Pro plan, so this install syncs its tickers: {Message}",
                exception.Message
            );
            await SaveSpent(sync);
            return false;
        }
        catch (EquiblesApiException exception) when (exception.IsQuotaExhausted)
        {
            LogPaused(exception);
            await SaveSpent(sync);
            return true;
        }
        catch (EquiblesApiException exception)
            when (exception.IsCredentialRejected && string.IsNullOrEmpty(_options.ApiKey))
        {
            await ForgetAccessToken(exception, cancellationToken);
            return true;
        }
        catch (Exception exception) when (IsTransient(exception, cancellationToken))
        {
            await _errorReporter.Report(
                ErrorSource.EquiblesPriceSync,
                "Reading the market file",
                exception
            );
            await SaveSpent(sync);
            return true;
        }

        foreach (var (series, cost, whole) in await DueListings(watched, cancellationToken))
        {
            if (!Affordable(sync, cost))
            {
                _logger.LogInformation(
                    "Equibles whole-market sync spent its {Budget} requests of the day",
                    _options.WholeMarketDailyRequests
                );
                return true;
            }
            _seriesRepository.ClearChangeTracker();
            var tracked = await _seriesRepository
                .GetAll()
                .Include(row => row.Listing)
                    .ThenInclude(listing => listing.Security)
                .SingleAsync(row => row.Id == series.Id, cancellationToken);
            var go = await SyncGuarded(
                tracked,
                whole
                    ? credential => FullSync(credential, tracked, cancellationToken)
                    : credential => ActionsSync(credential, tracked, cancellationToken),
                cancellationToken
            );
            await SaveSpent(sync);
            if (!go)
                return true;
        }
        // Retired listings come after the day's upkeep: a directory pass that drops many listings at once costs at
        // most what the budget has left.
        _seriesRepository.ClearChangeTracker();
        foreach (var series in await RetiredSeries(cancellationToken))
        {
            if (!Affordable(sync, RetiredReadCost))
                return true;
            var go = await SyncGuarded(
                series,
                credential => ReadRetired(credential, series, cancellationToken),
                cancellationToken
            );
            await SaveSpent(sync);
            if (!go)
                return true;
        }
        return true;
    }

    // Restated series come first, as their stored history mixes bases. Then listings awaiting a split the account may
    // still confirm, listings never fetched (one the account refused waits a week), the rolling refresh, and last the
    // weekly corporate-actions read. The refresh takes at most a thirtieth of each market's listings a day, less what
    // that market fetched in the last day, so listings first fetched together do not all come due again together, and
    // a newly named market's first fetches leave the other markets' refreshes their slots.
    private async Task<List<(EquiblesPriceSeries Series, int Cost, bool Whole)>> DueListings(
        IReadOnlyCollection<EquiblesPriceSeries> watched,
        CancellationToken cancellationToken
    )
    {
        var now = Now();
        var awaitingSplits = await ListingsAwaitingSplits(watched, cancellationToken);
        var refreshDays = (int)FullRefreshInterval.TotalDays;
        var refreshSlots = watched
            .GroupBy(series => series.Listing.MarketCountryCode)
            .ToDictionary(
                market => market.Key,
                market =>
                    Math.Max(
                        0,
                        (market.Count() + refreshDays - 1) / refreshDays
                            - market.Count(series => series.HistoryFetchedAt > now.AddDays(-1))
                    )
            );
        var due = new List<(EquiblesPriceSeries Series, int Rank)>();
        foreach (var series in watched)
        {
            if (
                series.RestatedAt is { } restatedAt
                && series.HistoryFetchedAt != null
                && (
                    series.LastSyncedAt is not { } tried
                    || tried < restatedAt
                    || tried < now.AddDays(-1)
                )
            )
                due.Add((series, 0));
            else if (
                series.HistoryFetchedAt != null
                && awaitingSplits.Contains(series.EquityListingId)
            )
                due.Add((series, 1));
            // A market named for the first time costs a whole history per listing, so its first fetches wait for the
            // day's US upkeep.
            else if (
                series.HistoryFetchedAt == null
                && !(series.LastSyncedAt > now - CorporateActionsInterval)
            )
                due.Add((series, series.Listing.MarketCountryCode == UnitedStates ? 2 : 5));
            // A listing the account stopped answering for is tried again a day later, not every cycle.
            else if (
                series.HistoryFetchedAt < now - FullRefreshInterval
                && !(series.LastSyncedAt > now.AddDays(-1))
            )
                due.Add((series, 3));
            else if (ActionsReadDue(series, now))
                due.Add((series, 4));
        }
        // A refresh past the day's cap still gets its weekly corporate-actions read.
        var overflow = due.Where(item => item.Rank == 3)
            .GroupBy(item => item.Series.Listing.MarketCountryCode)
            .SelectMany(market =>
                market
                    .OrderBy(item => item.Series.LastSyncedAt ?? DateTime.MinValue)
                    .Skip(refreshSlots[market.Key])
            )
            .ToHashSet();
        return due.Where(item => !overflow.Contains(item))
            .Concat(
                overflow
                    .Where(item => ActionsReadDue(item.Series, now))
                    .Select(item => (item.Series, Rank: 4))
            )
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Series.LastSyncedAt ?? DateTime.MinValue)
            .Select(item =>
                item.Rank is 1 or 4
                    ? (item.Series, ActionsReadCost, false)
                    : (item.Series, FullSyncCost, true)
            )
            .ToList();
    }

    private bool ActionsReadDue(EquiblesPriceSeries series, DateTime now) =>
        series.HistoryFetchedAt != null
        && !(series.CorporateActionsCheckedAt > now - CorporateActionsInterval)
        && !(series.LastSyncedAt > now.AddDays(-1));

    private async Task FullSync(
        string credential,
        EquiblesPriceSeries series,
        CancellationToken cancellationToken
    )
    {
        if (await FetchWholeSeries(credential, series, cancellationToken))
        {
            await SyncCorporateActions(credential, series, true, cancellationToken);
            await SyncProfileIfDue(credential, series, cancellationToken);
        }
        series.LastSyncedAt = Now();
        await _seriesRepository.SaveChanges();
    }

    // The account's stock profile files the company under an industry and sector, and its valuation gives the market
    // value's share base; both are read about monthly.
    private async Task SyncProfileIfDue(
        string credential,
        EquiblesPriceSeries series,
        CancellationToken cancellationToken
    )
    {
        if (series.ProfileCheckedAt > Now() - FullRefreshInterval)
            return;
        var profile = await ReadUnlessMissing(() =>
            _apiClient.GetStockProfile(credential, series.Ticker, cancellationToken)
        );
        if (profile != null)
        {
            await _classification.Classify(
                series.Listing,
                profile.Sector,
                profile.Industry,
                cancellationToken
            );
            var website = profile.Website?.Trim();
            // A longer address than the company's website column holds could never be stored on it.
            series.Website = string.IsNullOrEmpty(website) || website.Length > 256 ? null : website;
        }
        var valuation = await ReadUnlessMissing(() =>
            _apiClient.GetValuation(credential, series.Ticker, cancellationToken)
        );
        // The store keeps a company's market value in its listing's trading currency: USD for a US listing, the
        // account's local value for one outside the US when it is in that currency. A value that belongs to another of
        // the company's securities says nothing of this listing's.
        var marketCap =
            valuation == null || valuation.MarketCapWithheldReason == "CapOnAnotherSecurity" ? null
            : series.Listing.MarketCountryCode == "US" ? valuation.MarketCap
            : valuation.MarketCapCurrency == series.Listing.TradingCurrency
                ? valuation.LocalMarketCap
            : null;
        var usable = marketCap > 0 && valuation.MarketCapCloseDate != null;
        series.MarketCap = usable ? marketCap : null;
        series.MarketCapCloseDate = usable ? valuation.MarketCapCloseDate : null;
        series.ProfileCheckedAt = Now();
        await _seriesRepository.SaveChanges();
    }

    // The account answers 404 when it holds no figure at all for the stock, such as a fund's valuation.
    private static async Task<T> ReadUnlessMissing<T>(Func<Task<T>> read)
        where T : class
    {
        try
        {
            return await read();
        }
        catch (EquiblesApiException exception) when (exception.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task ActionsSync(
        string credential,
        EquiblesPriceSeries series,
        CancellationToken cancellationToken
    )
    {
        await SyncCorporateActions(credential, series, false, cancellationToken);
        series.LastSyncedAt = Now();
        await _seriesRepository.SaveChanges();
    }

    // A series fetched before the end of a day the account lists it as adjusted holds the old basis, so it is flagged
    // for a whole fetch; so is one fetched in the hour after, since an adjustment is dated before its restated prices
    // commit. A market's days are read from that of its oldest stored fetch on, so no adjustment after one is missed.
    private async Task ReadAdjustments(
        string credential,
        EquiblesMarketSync sync,
        EquiblesMarketCursor cursor,
        IReadOnlyCollection<EquiblesPriceSeries> inMarket,
        IReadOnlyDictionary<string, EquiblesPriceSeries> bySymbol,
        CancellationToken cancellationToken
    )
    {
        var now = Now();
        var day =
            cursor.AdjustmentsReadThrough?.AddDays(1)
            ?? (
                inMarket.Min(series => series.HistoryFetchedAt) is { } oldest
                    ? DateOnly.FromDateTime(oldest - AdjustmentsCompleteAfter)
                    : Today()
            );
        while (now >= Midnight(day.AddDays(1)) + AdjustmentsCompleteAfter && Affordable(sync, 1))
        {
            var adjustments = await _apiClient.GetPriceAdjustments(
                credential,
                day,
                cursor.Market,
                cancellationToken
            );
            var restatedBy = Midnight(day.AddDays(1)) + AdjustmentsCompleteAfter;
            var flagged = adjustments
                .Data.Where(adjustment => adjustment.Ticker != null)
                .Select(adjustment => bySymbol.GetValueOrDefault(adjustment.Ticker))
                .Where(series =>
                    series != null
                    && series.HistoryFetchedAt < restatedBy
                    && series.RestatedAt == null
                )
                .ToList();
            await FlagRestated(flagged, cancellationToken);
            cursor.AdjustmentsReadThrough = day;
            await SaveSpent(sync, cursor);
            _seriesRepository.ClearChangeTracker();
            _logger.LogInformation(
                "Equibles price adjustments of {Market} on {Day}: {Count} stocks, {Flagged} stored series to fetch again",
                cursor.Market,
                day,
                adjustments.Data.Count,
                flagged.Count
            );
            day = day.AddDays(1);
        }
    }

    // Each complete session after the last stored one comes from the market file. The last stored sessions are read
    // again first: a restatement the account has not listed as an adjustment yet (a split held for review) shows as a
    // stored bar that disagrees, and its series is flagged before a session on the new basis extends it; and a bar that
    // landed after its session's file was read is added.
    private async Task ReadMarketDays(
        string credential,
        EquiblesMarketSync sync,
        EquiblesMarketCursor cursor,
        int listings,
        IReadOnlyDictionary<string, EquiblesPriceSeries> bySymbol,
        CancellationToken cancellationToken
    )
    {
        var us = cursor.Market == UnitedStates;
        var cost = us ? MarketDayCost : EquiblesApiClient.BulkCost(listings) + 1;
        var last = LastCompleteSession();
        if (cursor.BarsReadThrough is not { } readThrough)
            readThrough = last.AddDays(-FirstMarketDays);
        else if (readThrough < last)
        {
            foreach (
                var day in TrailingSessions(
                    readThrough,
                    us ? UsSessionsReadAgain : VenueSessionsReadAgain
                )
            )
            {
                if (!Affordable(sync, cost))
                    return;
                await MergeMarketDay(credential, cursor.Market, day, bySymbol, cancellationToken);
                await SaveSpent(sync, cursor);
                _seriesRepository.ClearChangeTracker();
            }
        }
        for (
            var day = NextWeekday(readThrough);
            day <= last && Affordable(sync, cost);
            day = NextWeekday(day)
        )
        {
            await MergeMarketDay(credential, cursor.Market, day, bySymbol, cancellationToken);
            cursor.BarsReadThrough = day;
            await SaveSpent(sync, cursor);
            _seriesRepository.ClearChangeTracker();
        }
    }

    // A series not fetched yet, or flagged for a whole fetch, takes its sessions from that fetch instead. A row in
    // another currency than its listing trades in is no price of that listing.
    private async Task MergeMarketDay(
        string credential,
        string market,
        DateOnly day,
        IReadOnlyDictionary<string, EquiblesPriceSeries> bySymbol,
        CancellationToken cancellationToken
    )
    {
        var file = await _apiClient.GetBulkPrices(credential, day, market, cancellationToken);
        var mapped = file
            .Data.Where(bar => bar.Ticker != null)
            .Select(bar => (Bar: bar, Series: bySymbol.GetValueOrDefault(bar.Ticker)))
            .Where(item =>
                item.Series != null
                && (
                    item.Series.Listing.MarketCountryCode == UnitedStates
                        ? item.Bar.Currency is null or "USD"
                        : item.Bar.Currency == item.Series.Listing.TradingCurrency
                )
            )
            .ToList();
        var writable = mapped
            .Where(item => item.Series.HistoryFetchedAt != null && item.Series.RestatedAt == null)
            .ToList();
        var restated = await _seriesWriter.MergeDay(
            writable.Select(item => (item.Series.Listing, item.Bar)).ToList(),
            cancellationToken
        );
        await FlagRestated(
            writable
                .Where(item => restated.Contains(item.Series.EquityListingId))
                .Select(item => item.Series)
                .ToList(),
            cancellationToken
        );
        _logger.LogInformation(
            "Equibles market file of {Market} on {Day}: {Rows} rows, {Mapped} of this install's listings, {Written} written, {Restated} restated",
            market,
            day,
            file.Data.Count,
            mapped.Count,
            writable.Count - restated.Count,
            restated.Count
        );
    }

    // Sets the flag on the planning copies and on tracked rows, which the caller's next save stores with its cursor.
    private async Task FlagRestated(
        IReadOnlyCollection<EquiblesPriceSeries> flagged,
        CancellationToken cancellationToken
    )
    {
        if (flagged.Count == 0)
            return;
        var now = Now();
        var listingIds = flagged.Select(series => series.EquityListingId).ToList();
        foreach (
            var row in await _seriesRepository
                .GetByListings(listingIds)
                .ToListAsync(cancellationToken)
        )
            row.RestatedAt = now;
        foreach (var series in flagged)
            series.RestatedAt = now;
    }

    // The markets the whole-market sync mirrors: the US first, then each country named.
    private List<string> WholeMarkets() =>
        _options
            .WholeMarketCountries.Select(code => code?.Trim().ToUpperInvariant())
            .Where(code => code is { Length: 2 } && code != UnitedStates)
            .Where(HasSupportedWholeMarket)
            .Distinct()
            .Prepend(UnitedStates)
            .ToList();

    // The subscriber's country cursor walks completed weekdays. Declared venues that need another
    // settlement rule stay out of it until the country feed carries that rule.
    private bool HasSupportedWholeMarket(string country)
    {
        var date = DateOnly.FromDateTime(Now());
        var markets = EquityMarketCatalog
            .All.Where(market => market.CountryCode == country)
            .ToList();
        return markets.Count == 0
            || markets.Any(market =>
                !market.AwaitsPrices
                && !market.UseRegularWeekOutsideCalendar
                && market.WeekOn(date) == EquityTradingWeek.MondayToFriday
            );
    }

    private async Task<List<EquiblesMarketCursor>> MarketCursors(
        IReadOnlyList<string> markets,
        CancellationToken cancellationToken
    )
    {
        var stored = await _marketCursorRepository
            .GetAll()
            .Where(cursor => markets.Contains(cursor.Market))
            .ToDictionaryAsync(cursor => cursor.Market, cancellationToken);
        var cursors = markets
            .Select(market =>
                stored.GetValueOrDefault(market) ?? new EquiblesMarketCursor { Market = market }
            )
            .ToList();
        _marketCursorRepository.AddRange(
            cursors.Where(cursor => !stored.ContainsKey(cursor.Market))
        );
        await _marketCursorRepository.SaveChanges();
        return cursors;
    }

    private async Task<EquiblesMarketSync> MarketSync(CancellationToken cancellationToken)
    {
        var sync = await _marketSyncRepository.GetAll().SingleOrDefaultAsync(cancellationToken);
        if (sync == null)
        {
            sync = new EquiblesMarketSync();
            _marketSyncRepository.Add(sync);
        }
        RollBudgetDay(sync);
        await _marketSyncRepository.SaveChanges();
        _countedRequests = _apiClient.RequestsSpent;
        return sync;
    }

    // A cycle running past UTC midnight books what it spends after it to the new day.
    private void RollBudgetDay(EquiblesMarketSync sync)
    {
        if (sync.BudgetDay == Today())
            return;
        sync.BudgetDay = Today();
        sync.RequestsSpent = 0;
    }

    private bool Affordable(EquiblesMarketSync sync, int cost)
    {
        RollBudgetDay(sync);
        return sync.RequestsSpent + _apiClient.RequestsSpent - _countedRequests + cost
            <= _options.WholeMarketDailyRequests;
    }

    // One save carries the spend, the cursor and the series flags, so a crash never advances a cursor without them.
    // The rows are detached after each unit of work clears the tracker, so they are attached again here.
    private async Task SaveSpent(EquiblesMarketSync sync, EquiblesMarketCursor cursor = null)
    {
        RollBudgetDay(sync);
        sync.RequestsSpent += _apiClient.RequestsSpent - _countedRequests;
        _countedRequests = _apiClient.RequestsSpent;
        _marketSyncRepository.Update(sync);
        if (cursor != null)
            _marketCursorRepository.Update(cursor);
        await _marketSyncRepository.SaveChanges();
    }

    private DateOnly LastCompleteSession()
    {
        var now = Now();
        var day = DateOnly.FromDateTime(now).AddDays(-1);
        if (now < Midnight(day.AddDays(1)) + MarketDayCompleteAfter)
            day = day.AddDays(-1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            day = day.AddDays(-1);
        return day;
    }

    // The given session and the weekdays before it, oldest first.
    private static List<DateOnly> TrailingSessions(DateOnly newest, int count)
    {
        var days = new List<DateOnly> { newest };
        while (days.Count < count)
        {
            var day = days[0];
            do day = day.AddDays(-1);
            while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
            days.Insert(0, day);
        }
        return days;
    }

    private static DateOnly NextWeekday(DateOnly day)
    {
        do day = day.AddDays(1);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
        return day;
    }

    private static DateTime Midnight(DateOnly day) =>
        day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    private async Task<string> Credential(CancellationToken cancellationToken) =>
        !string.IsNullOrEmpty(_options.ApiKey)
            ? _options.ApiKey
            : await _connectionManager.GetAccessToken(cancellationToken);

    // Watched listings with a captured split not yet applied to their stored prices that the account may still
    // confirm: their corporate actions are read every cycle until it does. A split it never confirms (a small ratio,
    // or one still unconfirmed long after its date) and a pending dividend it does not list would each be read for
    // forever, so those wait for the weekly read.
    private async Task<HashSet<Guid>> ListingsAwaitingSplits(
        IReadOnlyCollection<EquiblesPriceSeries> watched,
        CancellationToken cancellationToken
    )
    {
        // The account confirms a split's restatement for US listings only, so a listing elsewhere never waits on one.
        var watchedIds = watched
            .Where(series => series.Listing.MarketCountryCode == "US")
            .Select(series => series.EquityListingId)
            .ToHashSet();
        var selection = await PendingSeries(cancellationToken);
        return selection
            .Where(row => row.Splits.Any(MayStillBeConfirmed))
            .Select(row => row.EquityListingId)
            .Where(watchedIds.Contains)
            .ToHashSet();
    }

    private bool MayStillBeConfirmed(PendingSplitSnapshot split) =>
        CertifiedSplitBasis.HasMaterialRatio(split.Numerator, split.Denominator)
        && split.EffectiveDate >= Today().AddDays(-SplitConfirmationWindowDays);

    // A dividend before the history floor is never selected: no fetch here can serve or restate it.
    private async Task<IReadOnlyList<PendingPriceReconciliationSeries>> PendingSeries(
        CancellationToken cancellationToken
    ) =>
        (
            await _reconciliation.SelectPendingSeries(
                0,
                Today(),
                SyncDateResolver.Resolve(default, _workerOptions),
                cancellationToken
            )
        ).Series;

    internal List<string> Watchlist() =>
        (_options.Tickers.Count > 0 ? _options.Tickers : _workerOptions.TickersToSync)
            .Select(ticker => ticker?.Trim().ToUpperInvariant())
            .Where(ticker => !string.IsNullOrEmpty(ticker))
            .Distinct()
            .ToList();

    // One series row per watched symbol (every US listing when null) naming exactly one listing the account prices: an
    // active US listing by its ticker, or an active verified listing on another exchange by MIC:TICKER.
    private async Task<List<EquiblesPriceSeries>> EnsureSeries(
        IReadOnlyCollection<string> tickers,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string> markets = null
    )
    {
        var usTickers = tickers
            ?.Where(ticker => !ticker.Contains(EquityListingSymbol.DisplaySeparator))
            .ToList();
        var venueSymbols =
            tickers?.Where(ticker => ticker.Contains(EquityListingSymbol.DisplaySeparator)).ToList()
            ?? [];
        var listings = await _listingRepository
            .GetActiveUsListings()
            .Where(listing => usTickers == null || usTickers.Contains(listing.Ticker))
            .Include(listing => listing.Security)
            .ToListAsync(cancellationToken);
        var unique = listings
            .GroupBy(listing => listing.Ticker)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToList();
        if (venueSymbols.Count > 0)
            unique.AddRange(
                await VerifiedVenueListings(
                    _listingRepository
                        .GetAll()
                        .Where(listing =>
                            venueSymbols.Contains(
                                listing.MarketIdentifierCode + ":" + listing.Ticker
                            )
                        ),
                    cancellationToken
                )
            );
        var countries = markets?.Where(market => market != UnitedStates).ToList() ?? [];
        if (countries.Count > 0)
            unique.AddRange(
                await VerifiedVenueListings(
                    _listingRepository
                        .GetAll()
                        .Where(listing => countries.Contains(listing.MarketCountryCode)),
                    cancellationToken
                )
            );
        foreach (
            var ticker in (tickers ?? []).Except(
                unique.Select(listing => EquityListingSymbol.Display(listing))
            )
        )
        {
            _logger.LogWarning(
                "Equibles price sync skips {Ticker}: it names no single listing in this install that the account prices",
                ticker
            );
        }

        var listingIds = unique.Select(listing => listing.Id).ToList();
        var series = await _seriesRepository
            .GetByListings(listingIds)
            .Include(row => row.Listing)
                .ThenInclude(listing => listing.Security)
            .ToListAsync(cancellationToken);
        // A listing back in the directory gets its last read again when it next leaves.
        foreach (var row in series.Where(row => row.RetiredReadAt != null))
            row.RetiredReadAt = null;
        // A listing renamed in place keeps its row; the account serves its series under the new symbol.
        foreach (
            var row in series.Where(row => row.Ticker != EquityListingSymbol.Display(row.Listing))
        )
        {
            row.Ticker = EquityListingSymbol.Display(row.Listing);
        }
        var known = series.Select(row => row.EquityListingId).ToHashSet();
        var added = unique
            .Where(listing => !known.Contains(listing.Id))
            .Select(listing => new EquiblesPriceSeries
            {
                EquityListingId = listing.Id,
                Listing = listing,
                Ticker = EquityListingSymbol.Display(listing),
            })
            .ToList();
        _seriesRepository.AddRange(added);
        series.AddRange(added);
        await _seriesRepository.SaveChanges();
        return series;
    }

    // Active, verified listings outside the US, one per MIC:TICKER symbol the account knows them by.
    private static async Task<List<EquityListing>> VerifiedVenueListings(
        IQueryable<EquityListing> candidates,
        CancellationToken cancellationToken
    )
    {
        var listings = await candidates
            .Where(listing =>
                listing.Active
                && listing.IdentityState == EquityIdentityState.Verified
                && listing.MarketCountryCode != UnitedStates
            )
            .Include(listing => listing.Security)
            .ToListAsync(cancellationToken);
        return listings
            .GroupBy(listing => EquityListingSymbol.Display(listing))
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToList();
    }

    private async Task Sync(
        string credential,
        EquiblesPriceSeries series,
        bool actionsPending,
        CancellationToken cancellationToken
    )
    {
        var fetchedWhole = false;
        // A periodic whole fetch also takes corrections to sessions older than the recent overlap.
        var wholeDue =
            series.HistoryFetchedAt == null
            || series.HistoryFetchedAt < Now() - FullRefreshInterval;
        if (wholeDue || !await MergeRecent(credential, series, cancellationToken))
            fetchedWhole = await FetchWholeSeries(credential, series, cancellationToken);

        var actionsDue =
            actionsPending
            || series.CorporateActionsCheckedAt == null
            || series.CorporateActionsCheckedAt < Now() - CorporateActionsInterval;
        if (fetchedWhole || actionsDue)
            await SyncCorporateActions(credential, series, fetchedWhole, cancellationToken);
        await SyncProfileIfDue(credential, series, cancellationToken);

        series.LastSyncedAt = Now();
        await _seriesRepository.SaveChanges();
    }

    // False when the recent bars can't simply be appended: the account restated the series, or the install fell
    // further behind than one page reaches. Either way the whole series is fetched again.
    private async Task<bool> MergeRecent(
        string credential,
        EquiblesPriceSeries series,
        CancellationToken cancellationToken
    )
    {
        var newest = await _priceRepository
            .GetByListing(series.EquityListingId)
            .MaxAsync(price => (DateOnly?)price.Date, cancellationToken);
        if (newest == null)
            return false;
        var bars = await _apiClient.GetDailyBars(
            credential,
            series.Ticker,
            newest.Value.AddDays(-RecentOverlapDays),
            Today(),
            cancellationToken
        );
        if (bars.Count >= EquiblesApiClient.PageSize)
            return false;
        var merge = await _seriesWriter.MergeRecent(series.Listing, bars, cancellationToken);
        return !merge.Restated;
    }

    // Mirrored US listings that left the install's directory and await their last read, oldest tried first. The account
    // names what became of a retired US ticker only; a MIC:TICKER symbol carries no such notice, so a listing elsewhere
    // is not read after it leaves.
    private async Task<List<EquiblesPriceSeries>> RetiredSeries(CancellationToken cancellationToken)
    {
        var triedBefore = Now().AddDays(-1);
        var candidates = await _seriesRepository
            .GetAll()
            .Where(series =>
                series.RetiredReadAt == null
                && series.HistoryFetchedAt != null
                && !series.Listing.Active
                && series.Listing.MarketCountryCode == UnitedStates
                && !(series.LastSyncedAt > triedBefore)
            )
            .Include(series => series.Listing)
                .ThenInclude(listing => listing.Security)
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
            return [];
        var listingIds = candidates.Select(series => series.EquityListingId).ToList();
        var since = Today().AddDays(-RetiredReadWindowDays);
        var recent = (
            await _priceRepository
                .GetAll()
                .Where(price => listingIds.Contains(price.EquityListingId) && price.Date >= since)
                .Select(price => price.EquityListingId)
                .Distinct()
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        return candidates
            .Where(series => recent.Contains(series.EquityListingId))
            .OrderBy(series => series.LastSyncedAt ?? DateTime.MinValue)
            .ToList();
    }

    // The sessions a listing traded between its last sync and leaving the directory, written only from an answer with
    // a listing notice: its bars are then the retired listing's own. Without one the ticker still trades at the
    // account, not retired there yet or another company's by now, and it is asked again the next day. Its dividends
    // and splits are read with it, so a split that restated the history is captured with the restated closes; the read
    // is done once the listing's last session is stored.
    private async Task ReadRetired(
        string credential,
        EquiblesPriceSeries series,
        CancellationToken cancellationToken
    )
    {
        series.LastSyncedAt = Now();
        var newest = await _priceRepository
            .GetByListing(series.EquityListingId)
            .MaxAsync(price => price.Date, cancellationToken);
        var history = await _apiClient.GetPriceHistory(
            credential,
            series.Ticker,
            newest.AddDays(-RecentOverlapDays),
            Today(),
            cancellationToken
        );
        // The dividends and splits are read, each answer its own too, before anything is written: the history is
        // never replaced without the actions that restated it.
        var served =
            history.ListingNotice == null
                ? null
                : await _apiClient.GetRetiredDividends(
                    credential,
                    series.Ticker,
                    cancellationToken
                );
        var splits =
            served == null
                ? null
                : await _apiClient.GetRetiredSplits(credential, series.Ticker, cancellationToken);
        if (splits != null)
        {
            var whole =
                history.Data.Count >= EquiblesApiClient.PageSize
                || (
                    await _seriesWriter.MergeRecent(series.Listing, history.Data, cancellationToken)
                ).Restated;
            var fetchedWhole =
                whole && await FetchWholeSeries(credential, series, cancellationToken, true);
            if (!whole || fetchedWhole)
            {
                await CaptureActions(
                    credential,
                    series,
                    served,
                    splits,
                    fetchedWhole,
                    cancellationToken,
                    true
                );
                if (await HoldsLastSession(series, history.ListingNotice))
                    series.RetiredReadAt = Now();
            }
        }
        await _seriesRepository.SaveChanges();
    }

    private async Task<bool> HoldsLastSession(
        EquiblesPriceSeries series,
        EquiblesListingNotice notice
    )
    {
        if (
            notice.DelistedOn is not { } lastSession
            || Today() > lastSession.AddDays(RetiredLastSessionWaitDays)
        )
            return true;
        return await _priceRepository
            .GetByListing(series.EquityListingId)
            .AnyAsync(price => price.Date >= lastSession);
    }

    // Reads every page before writing, so a quota stop part way leaves the stored series as it was. Reaches back to the
    // oldest stored session when that is older than the floor, so switching sources keeps an install's history. True
    // once the account's series is stored.
    private async Task<bool> FetchWholeSeries(
        string credential,
        EquiblesPriceSeries series,
        CancellationToken cancellationToken,
        bool retired = false
    )
    {
        var floor = SyncDateResolver.Resolve(default, _workerOptions);
        var oldestStored = await _priceRepository
            .GetByListing(series.EquityListingId)
            .MinAsync(price => (DateOnly?)price.Date, cancellationToken);
        var start = oldestStored < floor ? oldestStored.Value : floor;
        var bars = new List<EquiblesDailyBar>();
        var end = Today();
        while (end >= start)
        {
            var history = await _apiClient.GetPriceHistory(
                credential,
                series.Ticker,
                start,
                end,
                cancellationToken
            );
            // Each page of a retired listing's history must be the retired listing's own, or nothing is replaced.
            if (retired && history.ListingNotice == null)
                return false;
            var page = history.Data;
            bars.AddRange(page);
            if (page.Count < EquiblesApiClient.PageSize)
                break;
            end = page.Min(bar => bar.Date).AddDays(-1);
        }
        var stored = await _seriesWriter.ReplaceSeries(series.Listing, bars, cancellationToken);
        if (stored == 0)
        {
            _logger.LogWarning(
                "Equibles returned no storable daily bars of {Ticker}",
                series.Ticker
            );
            return false;
        }
        series.HistoryFetchedAt = Now();
        series.RestatedAt = null;
        _logger.LogInformation(
            "Equibles price sync stored {Count} daily bars of {Ticker}",
            stored,
            series.Ticker
        );
        return true;
    }

    private async Task SyncCorporateActions(
        string credential,
        EquiblesPriceSeries series,
        bool fetchedWhole,
        CancellationToken cancellationToken
    )
    {
        var served = await _apiClient.GetDividends(credential, series.Ticker, cancellationToken);
        var splits = await _apiClient.GetSplits(credential, series.Ticker, cancellationToken);
        await CaptureActions(
            credential,
            series,
            served,
            splits,
            fetchedWhole,
            cancellationToken,
            false
        );
    }

    private async Task CaptureActions(
        string credential,
        EquiblesPriceSeries series,
        IReadOnlyCollection<EquiblesDividend> served,
        IReadOnlyCollection<EquiblesSplit> splits,
        bool fetchedWhole,
        CancellationToken cancellationToken,
        bool retired
    )
    {
        var listing = series.Listing;
        var dividends = served
            .Select(dividend =>
            {
                // Kinds, the capital part and the part in shares travel together: without readable kinds, or with parts
                // that do not fit the amount or the kinds, the payment is stored unclassified and never dropped, since
                // its price effect still holds.
                var kinds =
                    dividend.ReturnOfCapitalPerShare is { } capital
                    && capital >= 0
                    && capital <= dividend.AmountPerShare
                    && (dividend.InKindPerShare ?? 0m) >= 0
                    && capital + (dividend.InKindPerShare ?? 0m) <= dividend.AmountPerShare
                        ? CashDividendKindNames.Parse(dividend.Kinds)
                        : CashDividendKinds.None;
                if (
                    kinds.HasFlag(CashDividendKinds.DistributionInShares)
                    != dividend.InKindPerShare > 0
                )
                    kinds = CashDividendKinds.None;
                // An account can establish a payment as all cash before it knows the kinds.
                var isAllCash =
                    dividend.InKindPerShare == 0m
                    && !CashDividendKindNames
                        .Parse(dividend.Kinds)
                        .HasFlag(CashDividendKinds.DistributionInShares);
                return new CapturedDividend
                {
                    ExDate = dividend.ExDate,
                    AmountPerShare = dividend.AmountPerShare,
                    Currency = dividend.Currency,
                    RecordDate = dividend.RecordDate,
                    PaymentDate = dividend.PaymentDate,
                    Source = CashDividendSource.EquiblesApi,
                    Kinds = kinds,
                    ReturnOfCapitalPerShare =
                        kinds == CashDividendKinds.None ? null : dividend.ReturnOfCapitalPerShare,
                    InKindPerShare =
                        kinds != CashDividendKinds.None ? dividend.InKindPerShare
                        : isAllCash ? 0m
                        : null,
                    // Kept as served: the capture drops a payment whose conversion it cannot read, so a converted
                    // amount is never stored as a stated one.
                    Conversion = dividend.ConvertedFrom is { } converted
                        ? new CashDividendConversion
                        {
                            FromCurrency = converted.Currency,
                            FromAmountPerShare = converted.AmountPerShare,
                            Rate = converted.Rate,
                            RateDate = converted.RateDate ?? default,
                        }
                        : null,
                };
            })
            .ToList();
        var capturedSplits = splits
            .Select(split => new CapturedSplit
            {
                EffectiveDate = split.EffectiveDate,
                Numerator = split.Numerator,
                Denominator = split.Denominator,
                Source = StockSplitSource.EquiblesApi,
            })
            .ToList();
        // The capture matches the listing's own ticker, which for a listing outside the US is not the MIC:TICKER
        // symbol the account is asked by.
        var (issuerId, listingId, ticker) = (
            listing.Security.EquityIssuerId,
            listing.Id,
            listing.Ticker
        );
        if (retired)
        {
            await _dividendCapture.CaptureForRetiredListing(
                issuerId,
                listingId,
                ticker,
                dividends,
                cancellationToken
            );
            await _splitCapture.CaptureForRetiredListing(
                issuerId,
                listingId,
                ticker,
                capturedSplits,
                cancellationToken
            );
        }
        else
        {
            await _dividendCapture.CaptureForListing(
                issuerId,
                listingId,
                ticker,
                dividends,
                cancellationToken
            );
            await _splitCapture.CaptureForListing(
                issuerId,
                listingId,
                ticker,
                capturedSplits,
                cancellationToken
            );
        }
        series.CorporateActionsCheckedAt = Now();

        await StampReconciled(
            credential,
            series,
            dividends,
            splits,
            fetchedWhole,
            cancellationToken,
            retired
        );
    }

    // A captured action counts as applied to stored prices (StockSplitQueries.AppliedEffective, the backtest loader)
    // only once the stored series is the account's restated one. The account says per split whether its restatement
    // is confirmed; an unconfirmed split stays pending here as the account itself treats it, a boundary nothing
    // crosses, while the row's confirmed splits and the dividends it serves are stamped.
    private async Task StampReconciled(
        string credential,
        EquiblesPriceSeries series,
        IReadOnlyCollection<CapturedDividend> dividends,
        IReadOnlyCollection<EquiblesSplit> splits,
        bool fetchedWhole,
        CancellationToken cancellationToken,
        bool retired
    )
    {
        var servedExDates = dividends.Select(dividend => dividend.ExDate).ToHashSet();
        var confirmedDates = splits
            .Where(split => split.PriceHistoryAdjusted)
            .Select(split => split.EffectiveDate)
            .ToHashSet();
        // A row holding nothing the account confirms or serves can never be stamped, so it must not cost a whole
        // fetch every time.
        var ready = (
            await _reconciliation.SelectPendingSeries(
                series.Listing,
                Today(),
                SyncDateResolver.Resolve(default, _workerOptions),
                cancellationToken
            )
        )
            .Select(row =>
                row with
                {
                    Splits = row
                        .Splits.Where(split => confirmedDates.Contains(split.EffectiveDate))
                        .ToList(),
                }
            )
            .Where(row =>
                row.Splits.Count > 0
                || row.Dividends.Any(dividend => servedExDates.Contains(dividend.ExDate))
            )
            .ToList();
        if (ready.Count == 0)
            return;
        // Stamping says the stored closes carry the action, so the restated series must be what is stored.
        if (
            !fetchedWhole && !await FetchWholeSeries(credential, series, cancellationToken, retired)
        )
            return;
        foreach (var row in ready)
        {
            await _reconciliation.StampApplied(row, dividends, Today(), Now(), cancellationToken);
        }
    }

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;

    private DateOnly Today() => DateOnly.FromDateTime(Now());
}
