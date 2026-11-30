using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Common.Retry;
using Equibles.Integrations.Yahoo.Contracts;
using Equibles.Integrations.Yahoo.Models;
using Equibles.Integrations.Yahoo.Models.Responses;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Equibles.Integrations.Yahoo;

[Service(ServiceLifetime.Scoped, typeof(IYahooFinanceClient))]
public class YahooFinanceClient : IYahooFinanceClient
{
    private const string ChartBaseUrl = "https://query1.finance.yahoo.com/v8/finance/chart";
    private const string QuoteSummaryBaseUrl =
        "https://query1.finance.yahoo.com/v10/finance/quoteSummary";
    private const string CrumbUrl = "https://query1.finance.yahoo.com/v1/test/getcrumb";
    private const string CookieUrl = "https://fc.yahoo.com/";
    private const int MaxRetries = 3;
    private const int SessionLifetimeMinutes = 30;
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    // Yahoo has no documented limit; community reports ~60 req/min triggers blocking. Urgent
    // requests (YahooRequestPriority) go first, and the reserve keeps profile refreshes and
    // re-asks moving while a large market's new session is being read.
    private static readonly Common.RateLimiter.RateLimiter RateLimiter = new(
        maxRequests: 40,
        timeWindow: TimeSpan.FromMinutes(1),
        backgroundReserve: 12
    );

    // The budget every request waits on. The provider limits each sending address on its own, so a derived
    // client that sends from another address overrides it; one sending from this host keeps this one.
    protected virtual Common.RateLimiter.RateLimiter Budget => RateLimiter;

    // The profile read rides the key-statistics request; see GetKeyStatistics.
    private static readonly TimeSpan ProfileCarryLifetime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<
        string,
        (CompanyProfile Profile, DateTime FetchedAt)
    > _carriedProfiles = new(StringComparer.Ordinal);

    private static readonly SemaphoreSlim SessionSemaphore = new(1, 1);
    private static string _cachedCrumb;
    private static string _cachedCookieHeader;
    private static DateTime _sessionExpiry = DateTime.SpecifyKind(
        DateTime.MinValue,
        DateTimeKind.Utc
    );

    private static readonly DateTimeOffset UnixEpoch = new(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly HttpClient _httpClient;
    private readonly ILogger<YahooFinanceClient> _logger;

    public YahooFinanceClient(HttpClient httpClient, ILogger<YahooFinanceClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<List<HistoricalPrice>> GetHistoricalPrices(
        string ticker,
        DateOnly startDate,
        DateOnly endDate
    ) => (await GetChart(ticker, startDate, endDate)).Prices;

    // Single chart fetch that parses BOTH the daily price bars and any split
    // and dividend events Yahoo returns for the window (events=div|split).
    // Callers that need only prices go through GetHistoricalPrices; the split
    // and dividend captures piggyback on this same request so they cost no
    // extra HTTP round-trip.
    public async Task<YahooChartData> GetChart(string ticker, DateOnly startDate, DateOnly endDate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        // Yahoo stamps daily bars in the exchange's local time, but the
        // period1/period2 query bounds are UTC epoch seconds. An exchange east
        // of UTC has its startDate bar stamped before startDate-UTC-midnight,
        // so a naive window silently drops boundary days. Over-fetch by a full
        // day on each side (max real offset is ±14h) and trim to the exact
        // exchange-local [startDate, endDate] window after parsing.
        var period1 = ToUnixTimestamp(startDate.AddDays(-1));
        var period2 = ToUnixTimestamp(endDate.AddDays(2));

        var url =
            $"{ChartBaseUrl}/{Uri.EscapeDataString(ticker)}"
            + $"?period1={period1}&period2={period2}&interval=1d&events=div%7Csplit";

        var content = await SendWithRetry(url);
        var response = JsonConvert.DeserializeObject<YahooChartResponse>(content);

        var result = response?.Chart?.Result?.FirstOrDefault();
        if (result == null)
            return new YahooChartData();

        // Exchange-local offset (seconds). Adding it to a UTC epoch shifts the
        // instant into exchange-local time, so the existing UTC-based
        // FromUnixTimestamp then yields the correct trading-day calendar date.
        var offsetSeconds = result.Meta?.GmtOffset ?? 0;

        return new YahooChartData
        {
            SourceIdentity =
                result.Meta == null
                    ? null
                    : new YahooChartSourceIdentity
                    {
                        Symbol = result.Meta.Symbol,
                        Currency = result.Meta.Currency,
                        ExchangeCode = result.Meta.ExchangeCode,
                        ExchangeName = result.Meta.ExchangeName,
                        InstrumentType = result.Meta.InstrumentType,
                        ExchangeTimeZone = result.Meta.ExchangeTimezoneName,
                    },
            FirstTradeDate = result.Meta?.FirstTradeDate is > 0
                ? FromUnixTimestamp(result.Meta.FirstTradeDate.Value + offsetSeconds)
                : null,
            Prices = BuildPrices(result, ticker, offsetSeconds, startDate, endDate),
            Splits = BuildSplits(result.Events?.Splits, offsetSeconds, startDate, endDate),
            Dividends = BuildDividends(result.Events?.Dividends, offsetSeconds, startDate, endDate),
        };
    }

    private List<HistoricalPrice> BuildPrices(
        ChartResult result,
        string ticker,
        long offsetSeconds,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        if (result.Timestamp == null || result.Timestamp.Count == 0)
            return [];

        var quote = result.Indicators?.Quote?.FirstOrDefault();
        if (quote == null)
            return [];

        var adjCloseList = result.Indicators?.AdjClose?.FirstOrDefault()?.AdjustedClose;
        var prices = new List<HistoricalPrice>();
        var skipped = 0;
        var outsideWindow = 0;

        for (var i = 0; i < result.Timestamp.Count; i++)
        {
            // Trim the over-fetched window down to the requested range, on the
            // exchange-local calendar (not UTC) — otherwise boundary days land
            // on the wrong date or get dropped for non-UTC exchanges.
            var date = FromUnixTimestamp(result.Timestamp[i] + offsetSeconds);
            if (date < startDate || date > endDate)
            {
                outsideWindow++;
                continue;
            }

            var price = TryBuildPrice(quote, adjCloseList, i, date);
            if (price == null)
            {
                skipped++;
                continue;
            }

            prices.Add(price);
        }

        _logger.LogDebug(
            "Fetched {Count} historical prices for {Ticker} ({Skipped} incomplete, {OutsideWindow} outside window)",
            prices.Count,
            ticker,
            skipped,
            outsideWindow
        );
        return prices;
    }

    // Parse the split events into the requested window. Split timestamps are
    // dated on the same exchange-local calendar as the price bars (offset added
    // to the UTC epoch), trimmed to [startDate, endDate], and a split with a
    // non-positive denominator is dropped as unusable (it can't form a ratio).
    private static List<StockSplitEvent> BuildSplits(
        Dictionary<string, ChartSplit> splits,
        long offsetSeconds,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        var events = new List<StockSplitEvent>();
        if (splits == null)
            return events;

        foreach (var split in splits.Values)
        {
            if (split.Denominator <= 0)
                continue;

            var date = FromUnixTimestamp(split.Date + offsetSeconds);
            if (date < startDate || date > endDate)
                continue;

            events.Add(
                new StockSplitEvent
                {
                    Date = date,
                    Numerator = split.Numerator,
                    Denominator = split.Denominator,
                }
            );
        }

        return events;
    }

    // Parse the dividend events into the requested window. Dividend timestamps
    // are dated on the same exchange-local calendar as the price bars (offset
    // added to the UTC epoch), trimmed to [startDate, endDate], and a dividend
    // with a non-positive amount is dropped as unusable (a cash dividend is a
    // strictly-positive payout).
    private static List<CashDividendEvent> BuildDividends(
        Dictionary<string, ChartDividend> dividends,
        long offsetSeconds,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        var events = new List<CashDividendEvent>();
        if (dividends == null)
            return events;

        foreach (var dividend in dividends.Values)
        {
            if (dividend.Amount <= 0)
                continue;

            var date = FromUnixTimestamp(dividend.Date + offsetSeconds);
            if (date < startDate || date > endDate)
                continue;

            events.Add(new CashDividendEvent { Date = date, Amount = dividend.Amount });
        }

        return events;
    }

    // Build one HistoricalPrice from row i of the chart columns, or null when the row is
    // incomplete and should be skipped like a holiday gap.
    //
    // Yahoo occasionally returns a ragged payload — a timestamp array longer than the
    // OHLC/volume columns, a column with a null hole on a holiday / early-close row, or a
    // zeroed OHLC quartet for a delisted / halted ticker. Bound every column access and
    // require a coherent, strictly-positive OHLC quartet: an incomplete, non-positive,
    // or internally impossible row is skipped rather than emitted as a corrupt bar (e.g.
    // Close=0 with Volume>0, or Low above Open) or aborting the whole import.
    private static HistoricalPrice TryBuildPrice(
        ChartQuote quote,
        List<decimal?> adjCloseList,
        int i,
        DateOnly date
    )
    {
        T? At<T>(List<T?> col)
            where T : struct => i < col.Count ? col[i] : null;

        var open = At(quote.Open);
        var high = At(quote.High);
        var low = At(quote.Low);
        var close = At(quote.Close);
        // A real trading bar has every OHLC value present and strictly positive; a null
        // hole or a $0/negative price (delisted/halted ticker) is not a tradeable price.
        if (open is not > 0 || high is not > 0 || low is not > 0 || close is not > 0)
            return null;

        // Yahoo can briefly publish a complete but still-partial candle after UTC rollover.
        // Presence alone is insufficient: High and Low must contain both endpoint prices.
        if (high < open || high < close || low > open || low > close || high < low)
            return null;

        return new HistoricalPrice
        {
            Date = date,
            Open = Math.Round(open.Value, 4),
            High = Math.Round(high.Value, 4),
            Low = Math.Round(low.Value, 4),
            Close = Math.Round(close.Value, 4),
            // adjclose may be absent (no array / short) OR a null hole on a holiday-edge
            // row. Both mean "unavailable" → fall back to the day's Close, never 0.
            AdjustedClose = Math.Round(
                (adjCloseList != null ? At(adjCloseList) : null) ?? close.Value,
                4
            ),
            Volume = At(quote.Volume) ?? 0,
        };
    }

    public async Task<List<RecommendationTrend>> GetRecommendationTrends(string ticker)
    {
        var trends = (await GetQuoteSummaryResult(ticker, "recommendationTrend"))
            ?.RecommendationTrend
            ?.Trend;

        if (trends == null || trends.Count == 0)
            return [];

        var result = trends
            .Select(t => new RecommendationTrend
            {
                Period = t.Period,
                StrongBuy = t.StrongBuy,
                Buy = t.Buy,
                Hold = t.Hold,
                Sell = t.Sell,
                StrongSell = t.StrongSell,
            })
            .ToList();

        _logger.LogDebug(
            "Fetched {Count} recommendation trends for {Ticker}",
            result.Count,
            ticker
        );
        return result;
    }

    public async Task<KeyStatistics> GetKeyStatistics(string ticker)
    {
        // Request defaultKeyStatistics + summaryDetail together — Yahoo returns both
        // modules in a single HTTP round-trip when separated by a comma, so this costs
        // nothing extra over the previous shares-only call. The asset profile rides along too:
        // enrichment reads it right after, and a second request per stock spent a sixth of the
        // shared budget.
        var result = await GetQuoteSummaryResult(
            ticker,
            "defaultKeyStatistics,summaryDetail,assetProfile"
        );
        if (result == null)
            return null;
        CarryProfile(ticker, MapProfile(result.AssetProfile));
        if (result.DefaultKeyStatistics == null && result.SummaryDetail == null)
            return null;

        return new KeyStatistics
        {
            SharesOutstanding = result.DefaultKeyStatistics?.SharesOutstanding?.Raw ?? 0,
            ImpliedSharesOutstanding =
                result.DefaultKeyStatistics?.ImpliedSharesOutstanding?.Raw ?? 0,
            MarketCapitalization = result.SummaryDetail?.MarketCap?.Raw ?? 0,
        };
    }

    public async Task<CompanyProfile> GetCompanyProfile(string ticker)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        // Served once from the key-statistics response that just carried it; any other caller
        // makes its own request.
        if (
            _carriedProfiles.TryRemove(ticker, out var carried)
            && DateTime.UtcNow - carried.FetchedAt <= ProfileCarryLifetime
        )
            return carried.Profile;

        return MapProfile((await GetQuoteSummaryResult(ticker, "assetProfile"))?.AssetProfile);
    }

    private void CarryProfile(string ticker, CompanyProfile profile)
    {
        var now = DateTime.UtcNow;
        // A caller that never reads the profile must not grow the map for the client's lifetime.
        foreach (
            var stale in _carriedProfiles.Where(e => now - e.Value.FetchedAt > ProfileCarryLifetime)
        )
            _carriedProfiles.TryRemove(stale.Key, out _);
        _carriedProfiles[ticker] = (profile, now);
    }

    private static CompanyProfile MapProfile(AssetProfileContainer profile) =>
        profile == null
            ? null
            : new CompanyProfile
            {
                Sector = profile.Sector,
                Industry = profile.Industry,
                LongBusinessSummary = profile.LongBusinessSummary,
                Website = profile.Website,
            };

    private async Task<QuoteSummaryResult> GetQuoteSummaryResult(string ticker, string modules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        var url = $"{QuoteSummaryBaseUrl}/{Uri.EscapeDataString(ticker)}?modules={modules}";
        var content = await SendWithRetry(url);
        var response = JsonConvert.DeserializeObject<YahooQuoteSummaryResponse>(content);
        return response?.QuoteSummary?.Result?.FirstOrDefault();
    }

    // ── Session management (mirrors FINRA's token caching pattern) ──

    // Acquires the Yahoo crumb/cookie over a self-managed HttpClient. Exposed as
    // a protected virtual seam so tests can supply a session without the live
    // bootstrap round-trip (production behaviour is unchanged).
    protected virtual async Task<(string Crumb, string CookieHeader)> EnsureSession()
    {
        await SessionSemaphore.WaitAsync();
        try
        {
            if (_cachedCrumb != null && DateTime.UtcNow < _sessionExpiry)
            {
                return (_cachedCrumb, _cachedCookieHeader);
            }

            _logger.LogDebug("Acquiring Yahoo Finance session (cookie + crumb)");

            var cookieContainer = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                CookieContainer = cookieContainer,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseCookies = true,
            };
            using var sessionClient = new HttpClient(handler);
            ApplyBrowserHeaders(sessionClient);

            // Step 1: GET fc.yahoo.com to acquire session cookies (response is typically 404, that's expected)
            try
            {
                await sessionClient.GetAsync(CookieUrl);
            }
            catch (HttpRequestException)
            {
                // 404 is expected — we only need the cookies it sets
            }

            // Step 2: GET the crumb endpoint using the cookies from step 1
            var crumbResponse = await sessionClient.GetAsync(CrumbUrl);
            crumbResponse.EnsureSuccessStatusCode();
            var crumb = await crumbResponse.Content.ReadAsStringAsync();

            if (string.IsNullOrWhiteSpace(crumb))
            {
                throw new InvalidOperationException("Yahoo Finance returned an empty crumb");
            }

            // Extract cookies as a header string for use with the DI-injected HttpClient
            var cookieHeader = cookieContainer.GetCookieHeader(
                new Uri("https://query1.finance.yahoo.com")
            );

            _cachedCrumb = crumb;
            _cachedCookieHeader = cookieHeader;
            _sessionExpiry = DateTime.UtcNow.AddMinutes(SessionLifetimeMinutes);

            _logger.LogDebug(
                "Yahoo Finance session acquired, expires in {Minutes} minutes",
                SessionLifetimeMinutes
            );
            return (crumb, cookieHeader);
        }
        finally
        {
            SessionSemaphore.Release();
        }
    }

    private static async Task InvalidateSession()
    {
        await SessionSemaphore.WaitAsync();
        try
        {
            _cachedCrumb = null;
            _cachedCookieHeader = null;
            _sessionExpiry = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        }
        finally
        {
            SessionSemaphore.Release();
        }
    }

    // ── HTTP with retry (hybrid of FINRA's auth-retry and FRED's simple retry) ──

    // Protected so a derived client reuses this session, budget and retry ladder. Both the budget and
    // the crumb cache are static, so a separate client class sending from this host would open a second
    // budget against the same address and block the lane that gets there first.
    protected async Task<string> SendWithRetry(string baseUrl)
    {
        var (crumb, cookieHeader) = await EnsureSession();

        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            await Budget.WaitAsync(YahooRequestPriority.IsUrgent);

            var separator = baseUrl.Contains('?') ? "&" : "?";
            var url = $"{baseUrl}{separator}crumb={Uri.EscapeDataString(crumb)}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            ApplyBrowserHeaders(request);
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);

            using var response = await _httpClient.SendAsync(request);

            // Auth failure → refresh session and retry (like FINRA's token refresh on 401)
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                if (attempt >= MaxRetries)
                    break;
                _logger.LogWarning(
                    "Yahoo session expired ({StatusCode}), refreshing (attempt {Attempt}/{Max})",
                    (int)response.StatusCode,
                    attempt + 1,
                    MaxRetries
                );
                await InvalidateSession();
                (crumb, cookieHeader) = await EnsureSession();
                continue;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRetries)
            {
                var delay = ExponentialBackoff(attempt);
                _logger.LogWarning(
                    "Yahoo rate limited (429), retrying in {Delay}s (attempt {Attempt}/{Max})",
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                );
                await WaitForRetry(delay);
                continue;
            }

            if ((int)response.StatusCode >= 500 && attempt < MaxRetries)
            {
                var delay = ExponentialBackoff(attempt);
                _logger.LogWarning(
                    "Yahoo server error ({StatusCode}), retrying in {Delay}s (attempt {Attempt}/{Max})",
                    (int)response.StatusCode,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                );
                await WaitForRetry(delay);
                continue;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync();
        }

        throw new HttpRequestException("Max retries exceeded for Yahoo Finance request");
    }

    // Thin forwarder so existing reflection-based backoff tests still find the method.
    private static TimeSpan ExponentialBackoff(int attempt) => RetryBackoff.Exponential(attempt);

    private async Task WaitForRetry(TimeSpan delay)
    {
        Budget.PauseFor(delay);
        await Task.Delay(delay);
    }

    // ── Helpers ──

    private static void ApplyBrowserHeaders(HttpClient client) =>
        ApplyBrowserHeaders(client.DefaultRequestHeaders);

    private static void ApplyBrowserHeaders(HttpRequestMessage request) =>
        ApplyBrowserHeaders(request.Headers);

    private static void ApplyBrowserHeaders(HttpRequestHeaders headers)
    {
        headers.UserAgent.ParseAdd(BrowserUserAgent);
        headers.TryAddWithoutValidation("Accept", "text/html,application/json,*/*");
        headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
    }

    private static long ToUnixTimestamp(DateOnly date)
    {
        var dateTime = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return (long)(dateTime - UnixEpoch).TotalSeconds;
    }

    private static DateOnly FromUnixTimestamp(long timestamp)
    {
        var dateTime = UnixEpoch.AddSeconds(timestamp).UtcDateTime;
        return DateOnly.FromDateTime(dateTime);
    }
}
