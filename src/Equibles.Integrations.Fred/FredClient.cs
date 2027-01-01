using System.Globalization;
using System.Net;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Common.Retry;
using Equibles.Integrations.Fred.Configuration;
using Equibles.Integrations.Fred.Contracts;
using Equibles.Integrations.Fred.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Equibles.Integrations.Fred;

[Service(ServiceLifetime.Scoped, typeof(IFredClient))]
public class FredClient : IFredClient
{
    private const string ApiBaseUrl = "https://api.stlouisfed.org";
    private const int MaxRetries = 3;
    private const int MaxObservationsPerRequest = 100000;

    // Page size for /fred/release/dates. A month-forward per-release window is a
    // handful of rows, so one page normally suffices; the loop below is a safety net.
    private const int MaxReleaseDatesPerRequest = 1000;

    // FRED allows 120 requests/minute — use 100 to stay safely under
    private static readonly IRateLimiter RateLimiter = new Common.RateLimiter.RateLimiter(
        maxRequests: 100,
        timeWindow: TimeSpan.FromMinutes(1)
    );

    private readonly HttpClient _httpClient;
    private readonly ILogger<FredClient> _logger;
    private readonly FredOptions _options;

    public FredClient(
        HttpClient httpClient,
        ILogger<FredClient> logger,
        IOptions<FredOptions> options
    )
    {
        _httpClient = httpClient;
        _logger = logger;
        _options = options.Value;
    }

    public bool IsConfigured => !string.IsNullOrEmpty(_options.ApiKey);

    public async Task<FredSeriesRecord> GetSeriesMetadata(string seriesId)
    {
        _logger.LogDebug("Fetching FRED series metadata for {SeriesId}", seriesId);

        // FRED API only supports API key via query parameter (no header-based auth available).
        // HttpClient request logging should be suppressed to avoid exposing the key in logs.
        var url =
            $"{ApiBaseUrl}/fred/series?series_id={seriesId}&api_key={_options.ApiKey}&file_type=json";
        var content = await SendWithRetry(url);
        var response = JsonConvert.DeserializeObject<FredSeriesResponse>(content);

        return response?.Series?.FirstOrDefault();
    }

    public async Task<FredSeriesModification> GetSeriesModification(
        string seriesId,
        DateTimeOffset? ifModifiedSince
    )
    {
        var url =
            $"{ApiBaseUrl}/fred/series?series_id={seriesId}&api_key={_options.ApiKey}&file_type=json";
        HttpResponseMessage response;
        try
        {
            response = await Send(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.IfModifiedSince = ifModifiedSince;
                return await _httpClient.SendAsync(request);
            });
        }
        // FRED answers an unchanged series with a bodiless 304, which the shared retry loop raises
        // like any other status outside 2xx.
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotModified)
        {
            return FredSeriesModification.NotModified;
        }

        using (response)
        {
            var content = await ReadJson(response);
            // FRED's Last-Modified equals the series' last_updated; the body's copy covers an
            // answer without the header.
            var lastModified =
                response.Content.Headers.LastModified
                ?? ParseLastUpdated(
                    JsonConvert
                        .DeserializeObject<FredSeriesResponse>(content)
                        ?.Series?.FirstOrDefault()
                        ?.LastUpdated
                );
            return new FredSeriesModification(true, lastModified);
        }
    }

    // FRED states last_updated in its own Central time with an hour offset: "2026-12-04 07:50:38-06".
    private static DateTimeOffset? ParseLastUpdated(string value) =>
        DateTimeOffset.TryParseExact(
            value,
            "yyyy-MM-dd HH:mm:sszz",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed
        )
            ? parsed
            : null;

    public async Task<List<FredSeriesRecord>> SearchSeries(string searchText, int limit = 25)
    {
        if (string.IsNullOrWhiteSpace(searchText))
            return [];

        var boundedLimit = Math.Clamp(limit, 1, 100);
        _logger.LogDebug("Searching FRED series for {SearchText}", searchText);
        var url =
            $"{ApiBaseUrl}/fred/series/search"
            + $"?search_text={Uri.EscapeDataString(searchText.Trim())}"
            + $"&api_key={_options.ApiKey}"
            + "&file_type=json"
            + "&order_by=popularity"
            + "&sort_order=desc"
            + $"&limit={boundedLimit}";
        var content = await SendWithRetry(url);
        return JsonConvert.DeserializeObject<FredSeriesResponse>(content)?.Series ?? [];
    }

    public async Task<List<FredObservationRecord>> GetObservations(
        string seriesId,
        DateOnly? startDate = null,
        DateOnly? endDate = null
    )
    {
        _logger.LogDebug(
            "Fetching FRED observations for {SeriesId} from {StartDate}",
            seriesId,
            startDate
        );

        var allObservations = new List<FredObservationRecord>();
        var offset = 0;

        while (true)
        {
            var url =
                $"{ApiBaseUrl}/fred/series/observations"
                + $"?series_id={seriesId}"
                + $"&api_key={_options.ApiKey}"
                + $"&file_type=json"
                + $"&sort_order=asc"
                + $"&limit={MaxObservationsPerRequest}"
                + $"&offset={offset}";

            if (startDate.HasValue)
            {
                url += $"&observation_start={startDate.Value:yyyy-MM-dd}";
            }

            if (endDate.HasValue)
            {
                url += $"&observation_end={endDate.Value:yyyy-MM-dd}";
            }

            var content = await SendWithRetry(url);
            var response = JsonConvert.DeserializeObject<FredObservationsResponse>(content);

            if (response?.Observations == null || response.Observations.Count == 0)
                break;

            allObservations.AddRange(response.Observations);

            if (allObservations.Count >= response.Count)
                break;
            offset += response.Observations.Count;
        }

        _logger.LogDebug(
            "Fetched {Count} observations for {SeriesId}",
            allObservations.Count,
            seriesId
        );
        return allObservations;
    }

    public async Task<FredReleaseRecord> GetSeriesRelease(string seriesId)
    {
        _logger.LogDebug("Fetching FRED release for series {SeriesId}", seriesId);

        var url =
            $"{ApiBaseUrl}/fred/series/release?series_id={seriesId}&api_key={_options.ApiKey}&file_type=json";
        var content = await SendWithRetry(url);
        var response = JsonConvert.DeserializeObject<FredReleasesResponse>(content);

        return response?.Releases?.FirstOrDefault();
    }

    public async Task<List<FredReleaseDateRecord>> GetReleaseDates(
        int releaseId,
        DateOnly? realtimeStart = null,
        DateOnly? realtimeEnd = null,
        bool includeDatesWithNoData = true
    )
    {
        _logger.LogDebug(
            "Fetching FRED release dates for release {ReleaseId} from {RealtimeStart} to {RealtimeEnd}",
            releaseId,
            realtimeStart,
            realtimeEnd
        );

        var includeNoData = includeDatesWithNoData ? "true" : "false";
        var allReleaseDates = new List<FredReleaseDateRecord>();
        var offset = 0;

        while (true)
        {
            // Per-release endpoint on purpose: the global /fred/releases/dates feed
            // reliably 504s at offset >= 1000, so paging it aborts the whole import.
            // include_release_dates_with_no_data=true is what surfaces future scheduled
            // dates from the FRED release calendar — without it only realized dates return.
            // NOTE: this endpoint defaults realtime_start to 1776-07-04 (all history);
            // callers should pass realtimeStart to bound the window.
            var url =
                $"{ApiBaseUrl}/fred/release/dates"
                + $"?release_id={releaseId}"
                + $"&api_key={_options.ApiKey}"
                + $"&file_type=json"
                + $"&include_release_dates_with_no_data={includeNoData}"
                + $"&sort_order=asc"
                + $"&limit={MaxReleaseDatesPerRequest}"
                + $"&offset={offset}";

            if (realtimeStart.HasValue)
            {
                url += $"&realtime_start={realtimeStart.Value:yyyy-MM-dd}";
            }

            if (realtimeEnd.HasValue)
            {
                url += $"&realtime_end={realtimeEnd.Value:yyyy-MM-dd}";
            }

            var content = await SendWithRetry(url);
            var response = JsonConvert.DeserializeObject<FredReleasesDatesResponse>(content);

            if (response?.ReleaseDates == null || response.ReleaseDates.Count == 0)
                break;

            allReleaseDates.AddRange(response.ReleaseDates);

            if (allReleaseDates.Count >= response.Count)
                break;
            offset += response.ReleaseDates.Count;
        }

        _logger.LogDebug(
            "Fetched {Count} FRED release dates for release {ReleaseId}",
            allReleaseDates.Count,
            releaseId
        );
        return allReleaseDates;
    }

    private async Task<string> SendWithRetry(string url)
    {
        using var response = await Send(() => _httpClient.GetAsync(url));
        return await ReadJson(response);
    }

    private Task<HttpResponseMessage> Send(Func<Task<HttpResponseMessage>> send) =>
        HttpRetry.Send(
            send,
            RateLimiter,
            MaxRetries,
            "Max retries exceeded for FRED API request",
            (attempt, delay) =>
                _logger.LogWarning(
                    "FRED rate limited (429), retrying in {Delay}s (attempt {Attempt}/{Max})",
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                ),
            (statusCode, attempt, delay) =>
                _logger.LogWarning(
                    "FRED server error ({StatusCode}), retrying in {Delay}s (attempt {Attempt}/{Max})",
                    statusCode,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                )
        );

    private static async Task<string> ReadJson(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        // FRED's outage page arrives as a 200 HTML body. Parsing it as JSON failed once per
        // request and reported every curated series as its own error, hiding that the whole
        // API was down.
        if (IsHtmlPage(response, content))
            throw new FredUnavailableException(
                $"FRED answered {(int)response.StatusCode} with an HTML page instead of JSON",
                response.StatusCode
            );
        return content;
    }

    private static bool IsHtmlPage(HttpResponseMessage response, string content) =>
        response.Content.Headers.ContentType?.MediaType == "text/html"
        || content.TrimStart().StartsWith('<');

    // Thin forwarder so existing reflection-based backoff tests still find the method.
    private static TimeSpan ExponentialBackoff(int attempt) => RetryBackoff.Exponential(attempt);
}
