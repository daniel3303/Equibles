using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.EquiblesApi.BusinessLogic;
using Equibles.EquiblesApi.Data.Models;
using Equibles.EquiblesApi.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.EquiblesApi;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;
using Equibles.Worker;
using Equibles.Yahoo.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.EquiblesApi.HostedService.Services;

// Mirrors the daily bars, dividends and splits of the install's watchlist from its Equibles account. Each call
// spends one request of the account's daily limit, so a cycle stops while QuotaReserve requests remain and the
// least recently synced listings go first next time.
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

    private readonly IEquiblesApiClient _apiClient;
    private readonly EquiblesAccountConnectionManager _connectionManager;
    private readonly EquiblesPriceSeriesWriter _seriesWriter;
    private readonly EquiblesPriceSeriesRepository _seriesRepository;
    private readonly EquityListingRepository _listingRepository;
    private readonly EquityDailyStockPriceRepository _priceRepository;
    private readonly CashDividendCaptureManager _dividendCapture;
    private readonly StockSplitCaptureManager _splitCapture;
    private readonly CorporateActionPriceReconciliationManager _reconciliation;
    private readonly EquiblesApiOptions _options;
    private readonly WorkerOptions _workerOptions;
    private readonly ErrorReporter _errorReporter;
    private readonly ILogger<EquiblesPriceSyncService> _logger;

    public EquiblesPriceSyncService(
        IEquiblesApiClient apiClient,
        EquiblesAccountConnectionManager connectionManager,
        EquiblesPriceSeriesWriter seriesWriter,
        EquiblesPriceSeriesRepository seriesRepository,
        EquityListingRepository listingRepository,
        EquityDailyStockPriceRepository priceRepository,
        CashDividendCaptureManager dividendCapture,
        StockSplitCaptureManager splitCapture,
        CorporateActionPriceReconciliationManager reconciliation,
        IOptions<EquiblesApiOptions> options,
        IOptions<WorkerOptions> workerOptions,
        ErrorReporter errorReporter,
        ILogger<EquiblesPriceSyncService> logger
    )
    {
        _apiClient = apiClient;
        _connectionManager = connectionManager;
        _seriesWriter = seriesWriter;
        _seriesRepository = seriesRepository;
        _listingRepository = listingRepository;
        _priceRepository = priceRepository;
        _dividendCapture = dividendCapture;
        _splitCapture = splitCapture;
        _reconciliation = reconciliation;
        _options = options.Value;
        _workerOptions = workerOptions.Value;
        _errorReporter = errorReporter;
        _logger = logger;
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        if (await Credential(cancellationToken) == null)
        {
            _logger.LogInformation(
                "Equibles price sync is idle: set EquiblesApi:ApiKey or connect an Equibles account on the Status page"
            );
            return;
        }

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
            // Read per ticker: a long first sync can outlive an access token, which this refreshes.
            var credential = await Credential(cancellationToken);
            if (credential == null)
                return;
            try
            {
                await Sync(
                    credential,
                    series,
                    awaitingSplits.Contains(series.EquityListingId),
                    cancellationToken
                );
            }
            catch (EquiblesApiException exception) when (exception.IsQuotaExhausted)
            {
                _logger.LogInformation(
                    "Equibles price sync paused until {ResetsAt:u}: {Message}",
                    exception.ResetsAt,
                    exception.Message
                );
                return;
            }
            catch (EquiblesApiException exception) when (exception.StatusCode == 404)
            {
                _logger.LogWarning(
                    "Equibles has no prices for {Ticker}: {Message}",
                    series.Ticker,
                    exception.Message
                );
                series.LastSyncedAt = DateTime.UtcNow;
                await _seriesRepository.SaveChanges();
            }
            catch (EquiblesApiException exception)
                when (exception.IsCredentialRejected && string.IsNullOrEmpty(_options.ApiKey))
            {
                // An access token can be revoked before it expires; the next cycle refreshes, and a refused refresh
                // shows the account page's "connect again" message.
                await _connectionManager.ForgetAccessToken(cancellationToken);
                _logger.LogWarning(
                    "Equibles rejected this install's access token: {Message}",
                    exception.Message
                );
                return;
            }
            catch (Exception exception)
                when (exception
                        is EquiblesApiException { IsCredentialRejected: false }
                            or HttpRequestException
                    || exception is TaskCanceledException
                        && !cancellationToken.IsCancellationRequested
                )
            {
                // A ticker that keeps failing goes to the back of the queue, so it neither holds up the others nor
                // spends the daily limit on every retry of the cycle.
                await _errorReporter.Report(
                    ErrorSource.EquiblesPriceSync,
                    $"Syncing {series.Ticker}",
                    exception
                );
                series.LastSyncedAt = DateTime.UtcNow;
                await _seriesRepository.SaveChanges();
            }
        }
    }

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
        var watchedIds = watched.Select(series => series.EquityListingId).ToHashSet();
        var selection = await PendingSeries(cancellationToken);
        return selection
            .Where(row => row.Splits.Any(MayStillBeConfirmed))
            .Select(row => row.EquityListingId)
            .Where(watchedIds.Contains)
            .ToHashSet();
    }

    private static bool MayStillBeConfirmed(PendingSplitSnapshot split) =>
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

    // One series row per watched ticker that names exactly one active US listing quoted in major units: the API
    // answers prices in major units, so only such a listing can store them unconverted.
    private async Task<List<EquiblesPriceSeries>> EnsureSeries(
        IReadOnlyCollection<string> tickers,
        CancellationToken cancellationToken
    )
    {
        var listings = await _listingRepository
            .GetActiveUsListings()
            .Where(listing =>
                tickers.Contains(listing.Ticker)
                && (listing.QuoteUnitMultiplier == null || listing.QuoteUnitMultiplier == 1)
            )
            .Include(listing => listing.Security)
            .ToListAsync(cancellationToken);
        var unique = listings
            .GroupBy(listing => listing.Ticker)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToList();
        foreach (var ticker in tickers.Except(unique.Select(listing => listing.Ticker)))
        {
            _logger.LogWarning(
                "Equibles price sync skips {Ticker}: it names no single active US listing in this install",
                ticker
            );
        }

        var listingIds = unique.Select(listing => listing.Id).ToList();
        var series = await _seriesRepository
            .GetByListings(listingIds)
            .Include(row => row.Listing)
                .ThenInclude(listing => listing.Security)
            .ToListAsync(cancellationToken);
        // A listing renamed in place keeps its row; the account serves its series under the new symbol.
        foreach (var row in series.Where(row => row.Ticker != row.Listing.Ticker))
        {
            row.Ticker = row.Listing.Ticker;
        }
        var added = unique
            .Where(listing => series.All(row => row.EquityListingId != listing.Id))
            .Select(listing => new EquiblesPriceSeries
            {
                EquityListingId = listing.Id,
                Listing = listing,
                Ticker = listing.Ticker,
            })
            .ToList();
        _seriesRepository.AddRange(added);
        series.AddRange(added);
        await _seriesRepository.SaveChanges();
        return series;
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
            || series.HistoryFetchedAt < DateTime.UtcNow - FullRefreshInterval;
        if (wholeDue || !await MergeRecent(credential, series, cancellationToken))
            fetchedWhole = await FetchWholeSeries(credential, series, cancellationToken);

        var actionsDue =
            actionsPending
            || series.CorporateActionsCheckedAt == null
            || series.CorporateActionsCheckedAt < DateTime.UtcNow - CorporateActionsInterval;
        if (fetchedWhole || actionsDue)
            await SyncCorporateActions(credential, series, fetchedWhole, cancellationToken);

        series.LastSyncedAt = DateTime.UtcNow;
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
        var merge = await _seriesWriter.MergeRecent(
            series.Listing,
            series.Ticker,
            bars,
            cancellationToken
        );
        return !merge.Restated;
    }

    // Reads every page before writing, so a quota stop part way leaves the stored series as it was. Reaches back to the
    // oldest stored session when that is older than the floor, so switching sources keeps an install's history. True
    // once the account's series is stored.
    private async Task<bool> FetchWholeSeries(
        string credential,
        EquiblesPriceSeries series,
        CancellationToken cancellationToken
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
            var page = await _apiClient.GetDailyBars(
                credential,
                series.Ticker,
                start,
                end,
                cancellationToken
            );
            bars.AddRange(page);
            if (page.Count < EquiblesApiClient.PageSize)
                break;
            end = page.Min(bar => bar.Date).AddDays(-1);
        }
        var stored = await _seriesWriter.ReplaceSeries(
            series.Listing,
            series.Ticker,
            bars,
            cancellationToken
        );
        if (stored == 0)
        {
            _logger.LogWarning(
                "Equibles returned no storable daily bars of {Ticker}",
                series.Ticker
            );
            return false;
        }
        series.HistoryFetchedAt = DateTime.UtcNow;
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
        var listing = series.Listing;
        var dividends = (
            await _apiClient.GetDividends(credential, series.Ticker, cancellationToken)
        )
            .Select(dividend => new CapturedDividend
            {
                ExDate = dividend.ExDate,
                AmountPerShare = dividend.AmountPerShare,
                Currency = dividend.Currency,
                RecordDate = dividend.RecordDate,
                PaymentDate = dividend.PaymentDate,
                Source = CashDividendSource.EquiblesApi,
            })
            .ToList();
        var splits = await _apiClient.GetSplits(credential, series.Ticker, cancellationToken);
        await _dividendCapture.CaptureForListing(
            listing.Security.EquityIssuerId,
            listing.Id,
            series.Ticker,
            dividends,
            cancellationToken
        );
        await _splitCapture.CaptureForListing(
            listing.Security.EquityIssuerId,
            listing.Id,
            series.Ticker,
            splits
                .Select(split => new CapturedSplit
                {
                    EffectiveDate = split.EffectiveDate,
                    Numerator = split.Numerator,
                    Denominator = split.Denominator,
                    Source = StockSplitSource.EquiblesApi,
                })
                .ToList(),
            cancellationToken
        );
        series.CorporateActionsCheckedAt = DateTime.UtcNow;

        await StampReconciled(
            credential,
            series,
            dividends,
            splits,
            fetchedWhole,
            cancellationToken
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
        CancellationToken cancellationToken
    )
    {
        var servedExDates = dividends.Select(dividend => dividend.ExDate).ToHashSet();
        var confirmedDates = splits
            .Where(split => split.PriceHistoryAdjusted)
            .Select(split => split.EffectiveDate)
            .ToHashSet();
        // A row holding nothing the account confirms or serves can never be stamped, so it must not cost a whole
        // fetch every time.
        var ready = (await PendingSeries(cancellationToken))
            .Where(row => row.EquityListingId == series.EquityListingId)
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
        if (!fetchedWhole && !await FetchWholeSeries(credential, series, cancellationToken))
            return;
        foreach (var row in ready)
        {
            await _reconciliation.StampApplied(
                row,
                dividends,
                Today(),
                DateTime.UtcNow,
                cancellationToken
            );
        }
    }

    private static DateOnly Today() => DateOnly.FromDateTime(DateTime.UtcNow);
}
