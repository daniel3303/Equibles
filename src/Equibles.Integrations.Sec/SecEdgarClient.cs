using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Equibles.Core.AutoWiring;
using Equibles.Core.Contracts;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Integrations.Sec.Models.Responses;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Equibles.Integrations.Sec;

[Service(ServiceLifetime.Scoped, typeof(ISecEdgarClient))]
public partial class SecEdgarClient : ISecEdgarClient, ISecEdgarSubmissionsClient
{
    // SEC has undocumented rolling-window rate limits beyond the 10 req/s rule; 5 req/s stays
    // comfortably under the documented ceiling while still leaving headroom before the 403
    // "Request Rate Threshold Exceeded" page (handled below via the penalty pause).
    // With no reserve, a background caller takes a slot only while no ordinary caller is waiting.
    // The HTTP continuations run independently after admission.
    private static readonly RateLimiter SharedRateLimiter = new(
        maxRequests: 5,
        timeWindow: TimeSpan.FromSeconds(1)
    );
    private const int MaxRetries = 10;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);

    // SEC blocks an IP that exceeds 10 req/s for 10 minutes, and — per its own
    // throttle page — *continuing to request during the block extends it*. SEC sends
    // no Retry-After, so a short exponential backoff would keep poking SEC inside the
    // window and renew the block indefinitely. When we detect the throttle we instead
    // idle the whole rate limiter for this full penalty so the block can auto-lift.
    // Configurable via Sec:RateLimitPauseSeconds (default 600); tests set 0 to stay fast.
    private static readonly TimeSpan DefaultRateLimitPause = TimeSpan.FromMinutes(10);
    private readonly TimeSpan _rateLimitPause;
    private readonly long _maxResponseContentBufferSize;

    private readonly RateLimiter _rateLimiter = SharedRateLimiter;
    private readonly HttpClient _httpClient;
    private readonly ILogger<SecEdgarClient> _logger;
    private readonly ISecRateLimitNotifier _rateLimitNotifier;
    private readonly CancellationToken _hostStopping;
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly ISecTickerDirectoryCaptureSink _tickerDirectorySink;

    // Caches the current company's submissions artifacts (main CIK*.json plus its
    // paginated CIK*-submissions-*.json archive pages) keyed by URL. The scraper
    // calls GetCompanyFilings once per synced document type (~13×) for the same
    // company; only the main JSON used to be cached, so every archive page of a
    // long-history filer was re-downloaded ~13× per company per cycle through the
    // shared rate-limit budget. The cache is scoped to one company: a main-URL
    // change clears it, so it never grows past a single filer's pages.
    private readonly Lock _submissionsCacheLock = new();
    private Dictionary<string, SubmissionsCacheEntry> _submissionsCache = new();
    private string _submissionsCacheMainUrl;
    private int _mainSubmissionsParseCount;
    private int _archiveSubmissionsParseCount;
    private const string BaseUrl = "https://data.sec.gov";
    private const string FilesBaseUrl = "https://www.sec.gov";

    internal int MainSubmissionsParseCount => Volatile.Read(ref _mainSubmissionsParseCount);
    internal int ArchiveSubmissionsParseCount => Volatile.Read(ref _archiveSubmissionsParseCount);

    // Optional: the worker supplies a publishing implementation so rate-limit
    // blocks surface on the bus; everywhere else (and in tests) it stays no-op.
    public SecEdgarClient(
        HttpClient httpClient,
        ILogger<SecEdgarClient> logger,
        IConfiguration configuration,
        ISecRateLimitNotifier rateLimitNotifier = null,
        IHostApplicationLifetime hostLifetime = null,
        ISecTickerDirectoryCaptureSink tickerDirectorySink = null
    )
    {
        _httpClient = httpClient;
        _logger = logger;
        _rateLimitNotifier = rateLimitNotifier ?? NullSecRateLimitNotifier.Instance;
        _hostStopping = hostLifetime?.ApplicationStopping ?? CancellationToken.None;
        _tickerDirectorySink = tickerDirectorySink ?? NullSecTickerDirectoryCaptureSink.Instance;

        var contactEmail = configuration["Sec:ContactEmail"];
        if (!string.IsNullOrWhiteSpace(contactEmail))
        {
            _httpClient.DefaultRequestHeaders.Add(
                "User-Agent",
                $"Equibles Open Source/1.0 ({contactEmail})"
            );
        }
        else
        {
            _logger.LogWarning(
                "Sec:ContactEmail not configured — SEC EDGAR requests will be blocked (403). "
                    + "Set SEC_CONTACT_EMAIL in your .env file."
            );
        }

        _httpClient.Timeout = TimeSpan.FromMinutes(2);
        // ResponseContentRead keeps HttpClient.Timeout and mid-body retries covering the body.
        // The buffer ceiling stops a runaway SEC response from exhausting the process.
        _maxResponseContentBufferSize = ReadMaxResponseBytes(configuration);
        _httpClient.MaxResponseContentBufferSize = _maxResponseContentBufferSize;

        var pauseSeconds = configuration["Sec:RateLimitPauseSeconds"];
        _rateLimitPause =
            int.TryParse(pauseSeconds, out var seconds) && seconds >= 0
                ? TimeSpan.FromSeconds(seconds)
                : DefaultRateLimitPause;
        _archiveRequestsPerSecond = ReadArchiveRate(configuration);
        _archiveMaxOutstanding = ReadArchiveMaxOutstanding(configuration);
    }

    internal SecEdgarClient(
        RateLimiter rateLimiter,
        HttpClient httpClient,
        ILogger<SecEdgarClient> logger,
        IConfiguration configuration,
        IHostApplicationLifetime hostLifetime = null,
        TimeProvider clock = null
    )
        : this(httpClient, logger, configuration, hostLifetime: hostLifetime)
    {
        _rateLimiter = rateLimiter;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<List<CompanyInfo>> GetActiveCompanies()
    {
        try
        {
            var companies = ParseCompaniesFromResponse(await ReadTickerDirectory());

            _logger.LogInformation(
                "Successfully retrieved {Count} active companies",
                companies.Count
            );
            return companies;
        }
        catch (OperationCanceledException) when (IsStopping(CancellationToken.None))
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving active companies");
            throw;
        }
    }

    public async Task<List<CompanyInfo>> GetUnlistedTickerRegistrants()
    {
        return ParseUnlistedRegistrantsFromResponse(await ReadTickerDirectory());
    }

    // Every read of the directory is offered to the capture sink, a failed one included: that the
    // file was read and said the same, or could not be read, is itself evidence.
    private async Task<CompanyTickersResponse> ReadTickerDirectory()
    {
        var url = $"{FilesBaseUrl}/files/company_tickers_exchange.json";
        _logger.LogDebug("Requesting: {Url}", url);

        var capture = new SecTickerDirectoryCapture(new Uri(url), _clock.GetUtcNow().UtcDateTime);
        CompanyTickersResponse directory;
        try
        {
            using var response = await SendWithRetryAsync(
                url,
                HttpCompletionOption.ResponseContentRead,
                configureRequest: _ =>
                    capture = capture with
                    {
                        RequestsSent = capture.RequestsSent + 1,
                        LastRequestSentAt = _clock.GetUtcNow().UtcDateTime,
                    }
            );
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync();
            var content = await response.Content.ReadAsStringAsync();
            capture = capture with
            {
                CompletedAt = _clock.GetUtcNow().UtcDateTime,
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
                LastModified = HeaderAsSent(response.Content.Headers, "Last-Modified"),
                ETag = HeaderAsSent(response.Headers, "ETag"),
            };
            directory = JsonConvert.DeserializeObject<CompanyTickersResponse>(content);
        }
        catch (Exception exception)
        {
            await _tickerDirectorySink.Captured(
                capture with
                {
                    CompletedAt = capture.CompletedAt ?? _clock.GetUtcNow().UtcDateTime,
                    Failure = exception,
                    Abandoned =
                        IsStopping(CancellationToken.None)
                        && exception
                            is OperationCanceledException { InnerException: not TimeoutException },
                }
            );
            throw;
        }

        var rows = ParseDirectoryRows(directory);
        var rowsRead = directory?.Data?.Count ?? 0;
        await _tickerDirectorySink.Captured(
            capture with
            {
                RowsRead = rowsRead,
                RowsUnusable = rowsRead - (rows?.Count ?? 0),
                // Rows of which none is usable mean the columns changed, not that nothing is listed.
                Rows = rowsRead > 0 && rows?.Count == 0 ? null : rows,
            }
        );
        return directory;
    }

    private static string HeaderAsSent(HttpHeaders headers, string name) =>
        headers.NonValidated.TryGetValues(name, out var values) ? values.ToString() : null;

    // Every row naming a registrant and a ticker, as stated, the blank-exchange ones the company
    // readers skip included. Null when the file lacks a column, which is a layout not known here.
    private static List<SecTickerDirectoryRow> ParseDirectoryRows(CompanyTickersResponse response)
    {
        if (response?.Fields == null || response.Data == null)
            return null;

        var cikIndex = response.Fields.IndexOf("cik");
        var nameIndex = response.Fields.IndexOf("name");
        var tickerIndex = response.Fields.IndexOf("ticker");
        var exchangeIndex = response.Fields.IndexOf("exchange");
        if (cikIndex == -1 || nameIndex == -1 || tickerIndex == -1 || exchangeIndex == -1)
            return null;

        return response
            .Data.Where(row => row != null)
            .Select(row => new SecTickerDirectoryRow(
                ValueAt(row, cikIndex),
                ValueAt(row, nameIndex),
                ValueAt(row, tickerIndex),
                ValueAt(row, exchangeIndex)
            ))
            .Where(row =>
                !string.IsNullOrWhiteSpace(row.Cik) && !string.IsNullOrWhiteSpace(row.Ticker)
            )
            .ToList();
    }

    public async Task<List<FundClassTicker>> GetFundClassTickers()
    {
        try
        {
            var url = $"{FilesBaseUrl}/files/company_tickers_mf.json";
            _logger.LogDebug("Requesting: {Url}", url);

            var content = await FetchStringAsync(url);
            var response = JsonConvert.DeserializeObject<CompanyTickersResponse>(content);
            var tickers = ParseFundClassTickers(response);

            _logger.LogInformation(
                "Successfully retrieved {Count} fund class tickers",
                tickers.Count
            );
            return tickers;
        }
        catch (OperationCanceledException) when (IsStopping(CancellationToken.None))
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving fund class tickers");
            throw;
        }
    }

    // Expected fields: ["cik","seriesId","classId","symbol"]. Positional like the company file;
    // a row missing its series id or symbol carries nothing usable and is skipped.
    internal static List<FundClassTicker> ParseFundClassTickers(CompanyTickersResponse response)
    {
        if (response?.Fields == null || response.Data == null)
            return [];

        var cikIndex = response.Fields.IndexOf("cik");
        var seriesIndex = response.Fields.IndexOf("seriesId");
        var classIndex = response.Fields.IndexOf("classId");
        var symbolIndex = response.Fields.IndexOf("symbol");
        if (seriesIndex == -1 || symbolIndex == -1)
            return [];

        var tickers = new List<FundClassTicker>(response.Data.Count);
        foreach (var row in response.Data)
        {
            var seriesId = ValueAt(row, seriesIndex);
            var symbol = ValueAt(row, symbolIndex);
            if (string.IsNullOrWhiteSpace(seriesId) || string.IsNullOrWhiteSpace(symbol))
                continue;

            tickers.Add(
                new FundClassTicker
                {
                    Cik = ValueAt(row, cikIndex),
                    SeriesId = seriesId.Trim(),
                    ClassId = ValueAt(row, classIndex),
                    Symbol = symbol.Trim().ToUpperInvariant(),
                }
            );
        }
        return tickers;
    }

    private static string ValueAt(List<object> row, int index) =>
        index >= 0 && index < row.Count ? row[index]?.ToString() : null;

    public async Task<string> GetEntityType(string cik)
    {
        var metadata = await GetCompanyMetadata(cik);
        return metadata?.EntityType;
    }

    public async Task<CompanyMetadata> GetCompanyMetadata(string cik)
    {
        try
        {
            var formattedCik = FormatCik(cik);
            var url = BuildUrl($"/submissions/CIK{formattedCik}.json");

            var content = await FetchStringAsync(url);
            var apiResponse = DeserializeMainSubmissions(content);

            if (apiResponse == null)
                return null;

            var parsedMain = ParseMainSubmissions(apiResponse);

            // Cache the submissions payload and its parsed representation keyed by URL so an
            // immediately following GetCompanyFilings(cik) — which hits the same
            // /submissions/CIK*.json URL — reuses both instead of re-fetching or re-parsing.
            // This keeps fiscal-year detection in the scraper net-zero extra SEC requests on
            // the common path.
            lock (_submissionsCacheLock)
            {
                SelectSubmissionsCache(url);
                _submissionsCache[url] = new SubmissionsCacheEntry(content, parsedMain);
            }

            var recentFilings = MaterializeFilings(parsedMain.RecentRows, cik);

            return new CompanyMetadata
            {
                Cik = cik,
                Name = apiResponse.Name,
                EntityType = apiResponse.EntityType,
                Sic = apiResponse.Sic,
                FilerCik = apiResponse.Cik,
                SicDescription = apiResponse.SicDescription,
                Category = apiResponse.Category,
                StateOfIncorporation = apiResponse.StateOfIncorporation,
                BusinessStateOrCountry = apiResponse.Addresses?.Business?.LocationCode,
                Exchanges = apiResponse.Exchanges ?? [],
                FiscalYearEnd = apiResponse.FiscalYearEnd,
                Website = apiResponse.Website,
                LatestAnnualReportFiledOn = SecRegistrantFilings.LatestAnnualReportFiledOn(
                    recentFilings
                ),
                AnnualReportPeriodEnds = SecRegistrantFilings.AnnualReportPeriodEnds(recentFilings),
                TransitionAnnualReportPeriodEnds =
                    SecRegistrantFilings.TransitionAnnualReportPeriodEnds(recentFilings),
                QuarterlyReportPeriodEnds = SecRegistrantFilings.QuarterlyReportPeriodEnds(
                    recentFilings
                ),
                TransitionQuarterlyReportPeriodEnds =
                    SecRegistrantFilings.TransitionQuarterlyReportPeriodEnds(recentFilings),
                PeriodicReportFileNumber = SecRegistrantFilings.PeriodicReportFileNumber(
                    recentFilings
                ),
                BdcElectionFiledOn = SecRegistrantFilings.LatestBdcElection(recentFilings),
                BdcWithdrawalFiledOn = SecRegistrantFilings.LatestBdcWithdrawal(recentFilings),
                SuccessorRegistration = SecRegistrantFilings.LatestSuccessorRegistration(
                    recentFilings
                ),
                HasArchivedFilings = apiResponse.Filings?.Files is { Count: > 0 },
            };
        }
        catch (HttpRequestException ex)
        {
            // HTTP errors (including exhausted 429 retries) propagate to caller
            _logger.LogError(ex, "HTTP error retrieving metadata for CIK: {Cik}", cik);
            throw;
        }
        catch (OperationCanceledException) when (IsStopping(CancellationToken.None))
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // No caller token reaches this read, so any other cancellation is the HttpClient timeout: a
            // failed read like any HTTP error, never the "not found" a null stands for.
            _logger.LogError(ex, "Timed out retrieving metadata for CIK: {Cik}", cik);
            throw new HttpRequestException(
                $"SEC EDGAR timed out reading metadata for CIK {cik}",
                ex
            );
        }
        catch (Exception ex)
        {
            // Non-HTTP errors (deserialization, etc.) — return null as "not found"
            _logger.LogError(ex, "Error retrieving metadata for CIK: {Cik}", cik);
            return null;
        }
    }

    public async Task<CompanyFactsResponse> GetCompanyFacts(
        string cik,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var formattedCik = FormatCik(cik);
            var url = BuildUrl($"/api/xbrl/companyfacts/CIK{formattedCik}.json");

            using var response = await SendWithRetryAsync(url, cancellationToken);

            // Companies with no XBRL facts return 404 — a normal "nothing to
            // ingest" outcome, not an error.
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;

            response.EnsureSuccessStatusCode();

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonConvert.DeserializeObject<CompanyFactsResponse>(content);
        }
        catch (HttpRequestException ex)
        {
            // HTTP errors (including exhausted 429 retries) propagate to caller
            _logger.LogError(ex, "HTTP error retrieving company facts for CIK: {Cik}", cik);
            throw;
        }
        catch (OperationCanceledException) when (IsStopping(cancellationToken))
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // Neither the caller nor the host is stopping, so this cancellation is the HttpClient
            // timeout: a failed read like any HTTP error, never the "not found" a null stands for.
            _logger.LogError(ex, "Timed out retrieving company facts for CIK: {Cik}", cik);
            throw new HttpRequestException(
                $"SEC EDGAR timed out reading company facts for CIK {cik}",
                ex
            );
        }
        catch (Exception ex)
        {
            // Non-HTTP errors (deserialization, etc.) — return null as "not found"
            _logger.LogError(ex, "Error retrieving company facts for CIK: {Cik}", cik);
            return null;
        }
    }

    // Returns the MAIN submissions payload for a company. A main-URL change means
    // a different company: drop the previous company's cached pages first so the
    // cache stays bounded to one filer. logCacheHit preserves the cache-hit log
    // line that GetCompanyFilings emitted before this was extracted.
    private async Task<string> GetCachedSubmissions(
        string url,
        bool logCacheHit = false,
        CancellationToken cancellationToken = default
    ) => (await GetCachedSubmissionsEntry(url, logCacheHit, cancellationToken)).RawJson;

    private async Task<SubmissionsCacheEntry> GetCachedSubmissionsEntry(
        string url,
        bool logCacheHit = false,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_submissionsCacheLock)
            SelectSubmissionsCache(url);

        return await GetCachedSubmissionsArtifactEntry(url, url, logCacheHit, cancellationToken);
    }

    private void SelectSubmissionsCache(string url)
    {
        if (_submissionsCacheMainUrl != url)
        {
            _submissionsCache = new();
            _submissionsCacheMainUrl = url;
        }
    }

    private void ForgetCachedSubmissions()
    {
        lock (_submissionsCacheLock)
        {
            _submissionsCache = new();
            _submissionsCacheMainUrl = null;
        }
    }

    // Returns any submissions artifact (main JSON or a paginated archive page)
    // within the current company scope, fetching and caching on first use.
    private async Task<string> GetCachedSubmissionsArtifact(
        string mainUrl,
        string url,
        bool logCacheHit = false,
        CancellationToken cancellationToken = default
    ) =>
        (
            await GetCachedSubmissionsArtifactEntry(mainUrl, url, logCacheHit, cancellationToken)
        ).RawJson;

    private async Task<SubmissionsCacheEntry> GetCachedSubmissionsArtifactEntry(
        string mainUrl,
        string url,
        bool logCacheHit = false,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<string, SubmissionsCacheEntry> cache = null;
        SubmissionsCacheEntry cached = null;
        lock (_submissionsCacheLock)
        {
            if (_submissionsCacheMainUrl == mainUrl)
            {
                cache = _submissionsCache;
                cache.TryGetValue(url, out cached);
            }
        }

        if (cached != null)
        {
            if (logCacheHit)
                _logger.LogDebug("Using cached content for URL: {Url}", url);
            return cached;
        }

        var content = await FetchStringAsync(url, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var entry = new SubmissionsCacheEntry(content);
        lock (_submissionsCacheLock)
        {
            // A read finishing after a CIK switch must leave the new filer's cache alone.
            if (cache != null && ReferenceEquals(cache, _submissionsCache))
            {
                if (cache.TryGetValue(url, out var existing))
                    return existing;
                cache[url] = entry;
            }
        }
        return entry;
    }

    public async Task<List<CompanyFormerName>> GetFormerCompanyNames(
        string cik,
        CancellationToken cancellationToken = default
    )
    {
        if (
            string.IsNullOrWhiteSpace(cik)
            || cik.Length > 10
            || cik.Any(c => c is < '0' or > '9')
            || cik.All(c => c == '0')
        )
            throw new ArgumentException("A numeric SEC CIK is required", nameof(cik));

        var formattedCik = FormatCik(cik);
        var content = await GetCachedSubmissions(
            BuildUrl($"/submissions/CIK{formattedCik}.json"),
            cancellationToken: cancellationToken
        );
        var response = JsonConvert.DeserializeObject<SecApiResponse>(content);
        if (string.IsNullOrWhiteSpace(response?.Cik) || FormatCik(response.Cik) != formattedCik)
            throw new InvalidDataException("SEC submissions do not identify the requested CIK");

        return response.FormerNames ?? [];
    }

    public async Task<List<FilingData>> GetCompanyFilings(
        string cik,
        string edgarForm = null,
        DateOnly? fromDate = null,
        DateOnly? toDate = null,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var formattedCik = FormatCik(cik);
            var url = BuildUrl($"/submissions/CIK{formattedCik}.json");

            var mainEntry = await GetCachedSubmissionsEntry(
                url,
                logCacheHit: true,
                cancellationToken: cancellationToken
            );
            var parsedMain = GetOrParseMainSubmissions(mainEntry);

            var filteredFilings = new List<FilingData>();
            var seenAccessions = new HashSet<string>(parsedMain.RecentRows.Length);

            AppendFilteredFilings(
                parsedMain.RecentRows,
                cik,
                edgarForm,
                fromDate,
                toDate,
                seenAccessions,
                filteredFilings
            );

            // Fetch older filings from archive files (SEC paginates older filings into separate JSON files)
            await AppendArchiveFilings(
                parsedMain.ArchiveFiles,
                cik,
                url,
                edgarForm,
                fromDate,
                toDate,
                seenAccessions,
                filteredFilings,
                cancellationToken
            );

            _logger.LogDebug(
                "Successfully retrieved {Count} filings for CIK: {Cik}",
                filteredFilings.Count,
                formattedCik
            );
            return filteredFilings;
        }
        catch (OperationCanceledException) when (IsStopping(cancellationToken))
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving filings for CIK: {Cik}", cik);
            throw;
        }
    }

    public async Task<DateOnly?> GetMostRecentReportDate(string cik, string edgarForm)
    {
        try
        {
            var formattedCik = FormatCik(cik);
            var url = BuildUrl($"/submissions/CIK{formattedCik}.json");

            var mainEntry = await GetCachedSubmissionsEntry(url);
            var parsedMain = GetOrParseMainSubmissions(mainEntry);

            DateOnly? mostRecent = null;
            foreach (var row in parsedMain.RecentRows)
            {
                if (
                    row.Form == edgarForm
                    && row.ReportDate != DateOnly.MinValue
                    && (!mostRecent.HasValue || row.ReportDate > mostRecent.Value)
                )
                {
                    mostRecent = row.ReportDate;
                }
            }

            return mostRecent;
        }
        catch (OperationCanceledException) when (IsStopping(CancellationToken.None))
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Could not retrieve most recent {FormType} report date for CIK {Cik}",
                edgarForm,
                cik
            );
            return null;
        }
    }

    private async Task AppendArchiveFilings(
        ParsedArchiveFile[] archiveFiles,
        string cik,
        string mainUrl,
        string edgarForm,
        DateOnly? fromDate,
        DateOnly? toDate,
        HashSet<string> seenAccessions,
        List<FilingData> filteredFilings,
        CancellationToken cancellationToken
    )
    {
        if (archiveFiles == null || archiveFiles.Length == 0)
            return;

        foreach (var archiveFile in archiveFiles)
        {
            // Skip archive files whose date range is entirely outside the requested window.
            // MaxValue/MinValue fallbacks make an unparseable date never trigger a skip,
            // matching the prior behavior where a failed parse left the archive included.
            if (fromDate.HasValue && archiveFile.FilingToOrMax < fromDate.Value)
            {
                _logger.LogDebug(
                    "Skipping archive {File} — all filings before {FromDate}",
                    archiveFile.Name,
                    fromDate
                );
                continue;
            }

            if (toDate.HasValue && archiveFile.FilingFromOrMin > toDate.Value)
            {
                _logger.LogDebug(
                    "Skipping archive {File} — all filings after {ToDate}",
                    archiveFile.Name,
                    toDate
                );
                continue;
            }

            var archiveUrl = BuildUrl($"/submissions/{archiveFile.Name}");
            _logger.LogDebug(
                "Loading archive filings from {File} ({Count} filings)",
                archiveFile.Name,
                archiveFile.FilingCount
            );

            // Cached within the current company scope: the scraper re-enumerates
            // the same archives once per synced document type.
            var archiveEntry = await GetCachedSubmissionsArtifactEntry(
                mainUrl,
                archiveUrl,
                cancellationToken: cancellationToken
            );
            var archiveRows = GetOrParseArchiveSubmissions(archiveEntry);
            AppendFilteredFilings(
                archiveRows,
                cik,
                edgarForm,
                fromDate,
                toDate,
                seenAccessions,
                filteredFilings
            );
        }
    }

    private ParsedMainSubmissions GetOrParseMainSubmissions(SubmissionsCacheEntry entry) =>
        entry.GetOrParseMain(ParseMainSubmissionsJson);

    private ParsedMainSubmissions ParseMainSubmissionsJson(string content) =>
        ParseMainSubmissions(DeserializeMainSubmissions(content));

    private SecApiResponse DeserializeMainSubmissions(string content)
    {
        Interlocked.Increment(ref _mainSubmissionsParseCount);
        return JsonConvert.DeserializeObject<SecApiResponse>(content);
    }

    private ParsedFilingRow[] GetOrParseArchiveSubmissions(SubmissionsCacheEntry entry) =>
        entry.GetOrParseArchive(ParseArchiveSubmissionsJson);

    private ParsedFilingRow[] ParseArchiveSubmissionsJson(string content)
    {
        Interlocked.Increment(ref _archiveSubmissionsParseCount);
        var archiveFilings = JsonConvert.DeserializeObject<RecentFilings>(content);
        return ParseFilingRows(archiveFilings);
    }

    private static ParsedMainSubmissions ParseMainSubmissions(SecApiResponse apiResponse)
    {
        if (apiResponse == null)
            return ParsedMainSubmissions.Empty;

        return new ParsedMainSubmissions(
            ParseFilingRows(apiResponse.Filings?.Recent),
            ParseArchiveFiles(apiResponse.Filings?.Files)
        );
    }

    private static ParsedArchiveFile[] ParseArchiveFiles(List<FilingsArchiveFile> files)
    {
        if (files == null || files.Count == 0)
            return [];

        var result = new ParsedArchiveFile[files.Count];
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[i];
            result[i] =
                file == null
                    ? null
                    : new ParsedArchiveFile(
                        file.Name,
                        file.FilingCount,
                        ParseInvariantDateOr(file.FilingFrom, DateOnly.MinValue),
                        ParseInvariantDateOr(file.FilingTo, DateOnly.MaxValue)
                    );
        }

        return result;
    }

    public async Task<string> GetDocumentContent(FilingData filing)
    {
        if (filing == null)
            throw new ArgumentNullException(nameof(filing), "Filing data cannot be null");

        if (string.IsNullOrEmpty(filing.AccessionNumber) || string.IsNullOrEmpty(filing.Cik))
            throw new ArgumentException("Filing data must contain valid AccessionNumber and Cik");

        return await GetDocumentContent(filing.AccessionNumber, filing.Cik);
    }

    public async Task<string> GetDocumentContent(
        string accessionNumber,
        string cik,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var url = GetDocumentUrl(cik, accessionNumber);

            _logger.LogDebug("Requesting document: {Url}", url);

            var content = await FetchStringAsync(url, cancellationToken);

            _logger.LogDebug(
                "Successfully retrieved document content ({Length} characters)",
                content.Length
            );
            return content;
        }
        catch (OperationCanceledException) when (IsStopping(cancellationToken))
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error retrieving document content for accession: {AccessionNumber}, CIK: {Cik}",
                accessionNumber,
                cik
            );
            throw;
        }
    }

    public Task<byte[]> GetDocumentFileBytes(
        string cik,
        string accessionNumber,
        string filename,
        CancellationToken cancellationToken = default
    ) => GetDocumentFileBytes(cik, accessionNumber, filename, false, cancellationToken);

    public Task<byte[]> GetDocumentFileBytesBehindOthers(
        string cik,
        string accessionNumber,
        string filename,
        CancellationToken cancellationToken = default
    ) => GetDocumentFileBytes(cik, accessionNumber, filename, true, cancellationToken);

    private async Task<byte[]> GetDocumentFileBytes(
        string cik,
        string accessionNumber,
        string filename,
        bool behindOthers,
        CancellationToken cancellationToken
    )
    {
        if (
            string.IsNullOrEmpty(cik)
            || string.IsNullOrEmpty(accessionNumber)
            || string.IsNullOrEmpty(filename)
        )
            throw new ArgumentException("cik, accessionNumber and filename are required");

        var url = BuildArchiveUrl(cik, accessionNumber, Uri.EscapeDataString(filename));

        _logger.LogDebug("Requesting filing artifact: {Url}", url);

        using var response = await SendWithRetryAsync(
            url,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken,
            behindOthers: behindOthers
        );

        // 404 means the parsed filename does not match a published artifact (renamed, case
        // mismatch, etc.). Return empty so the caller can warn-and-skip rather than retry-loop.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning("Filing artifact not found at {Url}", url);
            return [];
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<Stream> DownloadStream(string url)
    {
        var response = await SendWithRetryAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStreamAsync();
    }

    public async Task<SecByteRange> DownloadRange(
        string url,
        long offset,
        int count,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        using var response = await SendWithRetryAsync(
            url,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken,
            request => request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1)
        );
        response.EnsureSuccessStatusCode();
        var range = response.Content.Headers.ContentRange;
        if (
            response.StatusCode != HttpStatusCode.PartialContent
            || range?.From != offset
            || range.Length is not { } totalLength
        )
            throw new InvalidDataException($"SEC did not serve the requested byte range of {url}.");
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (bytes.Length != Math.Min(count, totalLength - offset))
            throw new InvalidDataException($"SEC served a truncated byte range of {url}.");
        return new SecByteRange(bytes, totalLength);
    }

    public async Task<List<EdgarRecentFilingEntry>> GetRecentFilings(
        int start = 0,
        int count = 100,
        CancellationToken cancellationToken = default
    )
    {
        var url =
            $"{FilesBaseUrl}/cgi-bin/browse-edgar?action=getcurrent&type=&company=&dateb=&owner=include&start={start}&count={count}&output=atom";
        var content = await FetchStringAsync(url, cancellationToken);
        return ParseRecentFilingsAtom(content);
    }

    /// <summary>
    /// Parses the "Latest Filings" ATOM payload. Entry shape:
    /// title "144 - Company Name (0001995137) (Reporting)", form type in the
    /// category term, accession in the id tag
    /// ("urn:tag:sec.gov,2008:accession-number=0001995137-26-000012").
    /// Entries missing a parseable CIK, form or accession are skipped rather
    /// than failing the page — the daily-index layer backstops anything lost.
    /// </summary>
    internal static List<EdgarRecentFilingEntry> ParseRecentFilingsAtom(string xml)
    {
        var entries = new List<EdgarRecentFilingEntry>();
        if (string.IsNullOrWhiteSpace(xml))
            return entries;

        System.Xml.Linq.XNamespace atom = "http://www.w3.org/2005/Atom";
        var feed = System.Xml.Linq.XDocument.Parse(xml);

        foreach (var entry in feed.Descendants(atom + "entry"))
        {
            var title = entry.Element(atom + "title")?.Value ?? string.Empty;
            var formType = entry
                .Elements(atom + "category")
                .FirstOrDefault()
                ?.Attribute("term")
                ?.Value;
            var id = entry.Element(atom + "id")?.Value ?? string.Empty;

            var accessionMarkerIndex = id.LastIndexOf('=');
            var accession =
                accessionMarkerIndex >= 0 && accessionMarkerIndex < id.Length - 1
                    ? id[(accessionMarkerIndex + 1)..].Trim()
                    : null;

            var cikMatch = RecentFilingCikPattern.Match(title);
            if (
                string.IsNullOrEmpty(formType)
                || string.IsNullOrEmpty(accession)
                || !cikMatch.Success
            )
                continue;

            // "144 - Camerana Niccolo (0001995137) (Reporting)" → name sits between
            // the first " - " and the CIK parenthesis.
            var nameStart = title.IndexOf(" - ", StringComparison.Ordinal);
            var companyName = nameStart >= 0 ? title[(nameStart + 3)..cikMatch.Index].Trim() : null;

            DateTimeOffset? updated = DateTimeOffset.TryParse(
                entry.Element(atom + "updated")?.Value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var parsedUpdated
            )
                ? parsedUpdated
                : null;

            entries.Add(
                new EdgarRecentFilingEntry
                {
                    Cik = cikMatch.Groups[1].Value,
                    FormType = formType,
                    AccessionNumber = accession,
                    CompanyName = companyName,
                    Updated = updated,
                }
            );
        }

        return entries;
    }

    // Matches the CIK parenthesis in a feed entry title, e.g. "(0001995137)".
    private static readonly System.Text.RegularExpressions.Regex RecentFilingCikPattern = new(
        @"\((\d{5,10})\)",
        System.Text.RegularExpressions.RegexOptions.Compiled
    );

    // 13F-HR and 13F-HR/A both start with this; the default form set for the
    // back-compatible GetDailyIndex.
    private static readonly string[] ThirteenFFormPrefixes = ["13F-HR"];

    public async Task<List<EdgarDailyIndexEntry>> GetDailyIndex(
        DateOnly date,
        CancellationToken cancellationToken = default
    )
    {
        var content = await FetchMasterIndexContent(date, cancellationToken);
        return content == null ? [] : ParseMasterIndex(content, date);
    }

    public async Task<List<EdgarDailyIndexEntry>> GetDailyIndexForForms(
        DateOnly date,
        IReadOnlyCollection<string> formPrefixes,
        CancellationToken cancellationToken = default
    )
    {
        var content = await FetchMasterIndexContent(date, cancellationToken);
        return content == null ? [] : ParseMasterIndexForForms(content, date, formPrefixes);
    }

    /// <summary>
    /// Fetches the raw pipe-delimited <c>master.idx</c> body for a day, or null
    /// when SEC published no index for that date (weekend/holiday). Throws when
    /// SEC is still throttling after retries so the caller holds its watermark.
    /// </summary>
    private async Task<string> FetchMasterIndexContent(
        DateOnly date,
        CancellationToken cancellationToken
    )
    {
        // EDGAR does not publish a daily index on weekends. The submission feed
        // remains the live path; this avoids a guaranteed missing-object request.
        if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return null;

        var quarter = (date.Month - 1) / 3 + 1;

        // Use the pipe-delimited master index, not the space-padded form.idx:
        // company names contain spaces and CIK is right-aligned in the legacy
        // fixed-width layout, so column-offset parsing is fragile. The master
        // index is unambiguous: CIK|Company Name|Form Type|Date Filed|File Name.
        var url =
            $"{FilesBaseUrl}/Archives/edgar/daily-index/{date.Year}/QTR{quarter}/master.{date.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}.idx";

        // SEC has no index on non-trading days. SendWithRetryAsync retries only the
        // recognizable rolling-window throttle page, so a 403 surfacing here is not a
        // transient throttle — it is either a genuine "no index for this date" or an
        // exhausted throttle, distinguished below. (A past date is NOT guaranteed to
        // have an index: weekends and market holidays — e.g. Memorial Day — have none,
        // and SEC's S3-backed Archives answer those with a 403, not a 404.)
        using var response = await SendWithRetryAsync(
            url,
            HttpCompletionOption.ResponseContentRead,
            cancellationToken
        );

        // A missing index on another date can still return 404.
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogInformation("No daily index published for {Date:yyyy-MM-dd}", date);
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            // SEC compresses error bodies even without an Accept-Encoding request, so
            // decode before inspecting; the raw bytes would be unreadable.
            var body = await ReadDecodedBody(response, cancellationToken);

            // NEVER skip a real throttle — that would silently drop a trading day's
            // filings. The rolling-window page survived SendWithRetryAsync's retries,
            // so SEC is still throttling: throw so the caller holds the sweep watermark
            // and re-sweeps the day next cycle.
            if (IsRateLimitThresholdPage(body))
            {
                response.EnsureSuccessStatusCode();
            }

            // ONLY skip when the body positively identifies a missing index object —
            // the S3 AccessDenied / NoSuchKey served for a non-trading day (holiday or
            // weekend). Skipping lets the sweep advance past it instead of looping.
            if (IsMissingIndexError(body))
            {
                _logger.LogInformation(
                    "No daily index published for {Date:yyyy-MM-dd} (non-trading day)",
                    date
                );
                return null;
            }

            // Any other 403 is unrecognized: be conservative and treat it as a fetch
            // failure rather than risk skipping a day that has filings.
            response.EnsureSuccessStatusCode();
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>
    /// Parses the pipe-delimited <c>master.idx</c> body
    /// (<c>CIK|Company Name|Form Type|Date Filed|File Name</c>), keeping only
    /// 13F-HR / 13F-HR/A rows with an all-digit CIK.
    /// </summary>
    private static List<EdgarDailyIndexEntry> ParseMasterIndex(
        string content,
        DateOnly fallbackDate
    )
    {
        var entries = new List<EdgarDailyIndexEntry>();

        foreach (var rawLine in content.Split('\n'))
        {
            if (TryParseMasterIndexLine(rawLine, fallbackDate, out var entry))
                entries.Add(entry);
        }

        return entries;
    }

    /// <summary>
    /// Like <see cref="ParseMasterIndex"/> but keeps rows whose form type starts
    /// with any of <paramref name="formPrefixes"/> (e.g. "SCHEDULE 13D",
    /// "SCHEDULE 13G"), so non-13F sweeps share the same parsing.
    /// </summary>
    private static List<EdgarDailyIndexEntry> ParseMasterIndexForForms(
        string content,
        DateOnly fallbackDate,
        IReadOnlyCollection<string> formPrefixes
    )
    {
        var entries = new List<EdgarDailyIndexEntry>();

        foreach (var rawLine in content.Split('\n'))
        {
            if (TryParseMasterIndexLineForForms(rawLine, fallbackDate, formPrefixes, out var entry))
                entries.Add(entry);
        }

        return entries;
    }

    private static bool TryParseMasterIndexLine(
        string rawLine,
        DateOnly fallbackDate,
        out EdgarDailyIndexEntry entry
    ) => TryParseMasterIndexLineForForms(rawLine, fallbackDate, ThirteenFFormPrefixes, out entry);

    private static bool TryParseMasterIndexLineForForms(
        string rawLine,
        DateOnly fallbackDate,
        IReadOnlyCollection<string> formPrefixes,
        out EdgarDailyIndexEntry entry
    )
    {
        entry = null;

        var line = rawLine.Trim();
        if (line.Length == 0)
            return false;

        var fields = line.Split('|');
        if (fields.Length < 5)
            return false;

        var cik = fields[0].Trim();
        var company = fields[1].Trim();
        var formType = fields[2].Trim();
        var dateFiled = fields[3].Trim();
        var fileName = fields[4].Trim();

        if (
            !formPrefixes.Any(prefix =>
                formType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            )
        )
            return false;

        // Header/preamble rows ("CIK", "Company Name", dashes) fail this.
        if (cik.Length == 0 || !cik.All(char.IsDigit))
            return false;

        // edgar/data/{cik}/{accession-with-dashes}.txt → accession number
        var accession = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrEmpty(accession))
            return false;

        entry = new EdgarDailyIndexEntry
        {
            FormType = formType,
            CompanyName = company,
            Cik = cik,
            DateFiled = ParseInvariantDateOr(dateFiled, fallbackDate),
            StatedFilingDate = DateOnly.TryParseExact(
                dateFiled,
                "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var stated
            )
                ? stated
                : null,
            AccessionNumber = accession,
        };
        return true;
    }

    public async Task<List<string>> GetFilingArtifactNames(
        string cik,
        string accessionNumber,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrEmpty(cik) || string.IsNullOrEmpty(accessionNumber))
            throw new ArgumentException("cik and accessionNumber are required");

        var url = BuildArchiveUrl(cik, accessionNumber, "index.json");

        using var response = await SendWithRetryAsync(url, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning("Filing index not found at {Url}", url);
            return [];
        }

        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var index = JsonConvert.DeserializeObject<FilingIndexResponse>(content);

        return index
                ?.Directory?.Item?.Where(item => !string.IsNullOrEmpty(item.Name))
                .Select(item => item.Name)
                .ToList()
            ?? [];
    }

    public async Task<string> GetFilingIndexPage(
        string cik,
        string accessionNumber,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrEmpty(cik) || string.IsNullOrEmpty(accessionNumber))
            throw new ArgumentException("cik and accessionNumber are required");

        // The page is named by the dashed accession number, whichever spelling the caller holds.
        var digits = accessionNumber.Replace("-", string.Empty);
        if (digits.Length != 18 || !digits.All(char.IsAsciiDigit))
            throw new ArgumentException($"'{accessionNumber}' is not an accession number");
        var url = BuildArchiveUrl(
            cik,
            accessionNumber,
            $"{digits[..10]}-{digits[10..12]}-{digits[12..]}-index.htm"
        );

        using var response = await SendWithRetryAsync(url, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogWarning("Filing index page not found at {Url}", url);
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public async Task<bool> FilingExists(
        string cik,
        string accessionNumber,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrEmpty(cik) || string.IsNullOrEmpty(accessionNumber))
            throw new ArgumentException("cik and accessionNumber are required");

        var url = BuildArchiveUrl(cik, accessionNumber, "index.json");

        using var response = await SendWithRetryAsync(url, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;

        response.EnsureSuccessStatusCode();
        return true;
    }

    // Send a retrying GET, throw on a non-success status, and return the fully-buffered body.
    private async Task<string> FetchStringAsync(
        string url,
        CancellationToken cancellationToken = default
    )
    {
        using var response = await SendWithRetryAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private Task<HttpResponseMessage> SendWithRetryAsync(
        string url,
        CancellationToken cancellationToken = default
    ) => SendWithRetryAsync(url, HttpCompletionOption.ResponseContentRead, cancellationToken);

    // Inside a background worker, chain off the worker's linked stopping token rather than
    // registering directly on ApplicationStopping: .NET invokes CTS callbacks LIFO, so a direct
    // per-request link would fire before the worker's own token flips to cancelled.
    private CancellationTokenSource LinkShutdownToken(CancellationToken cancellationToken)
    {
        var shutdown = WorkerLane.StoppingToken.CanBeCanceled
            ? WorkerLane.StoppingToken
            : _hostStopping;
        return ActiveBackoffWork is { } scope
            ? CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                shutdown,
                scope.Stopping
            )
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown);
    }

    private bool IsStopping(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
        || WorkerLane.StoppingToken.IsCancellationRequested
        || _hostStopping.IsCancellationRequested
        || ActiveBackoffWork?.Stopping.IsCancellationRequested == true;

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        string url,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken = default,
        Action<HttpRequestMessage> configureRequest = null,
        Func<HttpResponseMessage, CancellationToken, Task<string>> readForbiddenBody = null,
        Func<bool> canRetryForbidden = null,
        bool behindOthers = false
    )
    {
        // Many callers pass no token, so without the shutdown link a backoff (up to five minutes)
        // or a rate-limit pause would hold the whole host's shutdown open until it is killed.
        using var stopOrCaller = LinkShutdownToken(cancellationToken);
        cancellationToken = stopOrCaller.Token;

        // Inside an archive slice every request, retries included, waits behind all others and
        // under the background ceiling, whatever the caller asked for.
        using var archive = ArchiveLane.Value?.Start(url, completionOption);
        Task Pause(TimeSpan delay) =>
            archive?.Pause(delay, cancellationToken)
            ?? Task.Delay(delay, _clock, cancellationToken);

        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            var waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            await (
                archive?.Admit(_rateLimiter, cancellationToken)
                ?? _rateLimiter.WaitAsync(urgent: !behindOthers, cancellationToken)
            );

            var sw = System.Diagnostics.Stopwatch.StartNew();
            HttpResponseMessage response;
            try
            {
                // A request message is single-use, so each attempt builds its own.
                var request = SecRequestTiming.Get(url, waitStarted);
                configureRequest?.Invoke(request);
                response = await _httpClient.SendAsync(
                    request,
                    completionOption,
                    cancellationToken
                );
            }
            catch (HttpRequestException ex) when (IsResponseBufferLimit(ex))
            {
                throw ex as SecResponseTooLargeException
                    ?? new SecResponseTooLargeException(url, _maxResponseContentBufferSize, ex);
            }
            catch (HttpRequestException ex)
                when (IsTransientNetworkError(ex) && attempt < MaxRetries)
            {
                // DNS / socket / TLS failures (e.g. transient connectivity to www.sec.gov) are
                // retryable just like a 5xx — retry with backoff instead of surfacing them as
                // dashboard errors. Only a sustained outage exhausts retries and throws once.
                var delay = TransientBackoff(attempt);
                _logger.LogWarning(
                    ex,
                    "Transient network error reaching SEC EDGAR for {Url}, retrying in {Delay}s (attempt {Attempt}/{Max})",
                    url,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                );
                await PauseTransient(archive, delay, cancellationToken);
                continue;
            }
            sw.Stop();

            _logger.LogDebug(
                "SEC request {StatusCode} {Elapsed}ms {Url}",
                (int)response.StatusCode,
                sw.ElapsedMilliseconds,
                url
            );

            // A successful reach proves SEC is not blocking our IP; let the
            // notifier clear a prior block (it fires the recovery edge once).
            // Skip while the limiter is still throttled: a request that was
            // already in flight when a sibling tripped a block can return 200
            // here, and announcing "cleared" then would be a false signal.
            if (response.IsSuccessStatusCode && !_rateLimiter.IsThrottled)
            {
                await _rateLimitNotifier.Reachable(url);
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var delay = GetRateLimitPause(response);

                _logger.LogWarning(
                    "SEC EDGAR rate limited (429) for {Url}, pausing all SEC requests for {Delay}s (attempt {Attempt}/{Max})",
                    url,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                );

                // Pause first so the limiter (the source of truth) reflects the
                // block before we announce it — a concurrent success then sees
                // IsThrottled and won't publish a premature "cleared".
                _rateLimiter.PauseFor(delay);
                await _rateLimitNotifier.RateLimited(delay, url);

                if (attempt < MaxRetries)
                {
                    response.Dispose();
                    await Pause(delay);
                    continue;
                }
            }

            // SEC serves its "Request Rate Threshold Exceeded" throttle page with a
            // 403 (not a 429), so a burst that trips the rolling-window limit arrives
            // as a Forbidden carrying that HTML body. Back off and retry it like a 429.
            // Decode first: SEC gzips bodies even when none was requested, so the raw
            // bytes would not match the page. A genuine 403 (a non-trading-day index,
            // an access-restricted path) is not the throttle page, so it falls through
            // for the caller to classify.
            if (
                response.StatusCode == HttpStatusCode.Forbidden
                && (attempt < MaxRetries || readForbiddenBody != null)
            )
            {
                string body;
                try
                {
                    var readBody = readForbiddenBody ?? ReadDecodedBody;
                    body = await readBody(response, cancellationToken);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
                if (IsRateLimitThresholdPage(body))
                {
                    var delay = GetRateLimitPause(response);

                    _logger.LogWarning(
                        "SEC EDGAR throttled (403 threshold page) for {Url}, pausing all SEC requests for {Delay}s (attempt {Attempt}/{Max})",
                        url,
                        delay.TotalSeconds,
                        attempt + 1,
                        MaxRetries
                    );

                    _rateLimiter.PauseFor(delay);
                    await _rateLimitNotifier.RateLimited(delay, url);
                    if (attempt == MaxRetries || canRetryForbidden?.Invoke() == false)
                        return response;
                    response.Dispose();
                    await Pause(delay);
                    continue;
                }
            }

            if ((int)response.StatusCode >= 500 && attempt < MaxRetries)
            {
                var delay = GetRetryDelay(response, attempt);

                _logger.LogWarning(
                    "SEC EDGAR server error ({StatusCode}) for {Url}, retrying in {Delay}s (attempt {Attempt}/{Max})",
                    (int)response.StatusCode,
                    url,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                );

                response.Dispose();
                await PauseTransient(archive, delay, cancellationToken);
                continue;
            }

            return response;
        }

        throw new HttpRequestException(
            $"Max retries ({MaxRetries}) exceeded for SEC EDGAR request: {url}"
        );
    }

    // The pause applied when SEC reports its rate-limit threshold (a 429, or the 403
    // throttle page). SEC sends no Retry-After on these, so we idle for the full
    // configured penalty (default 10 min) — long enough for the IP block to auto-lift
    // rather than be renewed by our own retries. This penalty deliberately exceeds
    // MaxRetryDelay (which bounds the transient/5xx backoff): it models SEC's fixed
    // block window, not a backoff. An explicit Retry-After is still honored when
    // present (a future SEC change, and 0 in tests to stay fast), clamped so a
    // pathological value can't stall a processor indefinitely.
    private TimeSpan GetRateLimitPause(HttpResponseMessage response)
    {
        var ceiling = _rateLimitPause > MaxRetryDelay ? _rateLimitPause : MaxRetryDelay;

        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return delta > ceiling ? ceiling : delta;
        }

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var wait = date - _clock.GetUtcNow();
            if (wait <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return wait > ceiling ? ceiling : wait;
        }

        return _rateLimitPause;
    }

    private TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            return delta > MaxRetryDelay ? MaxRetryDelay : delta;
        }

        if (response.Headers.RetryAfter?.Date is { } date)
        {
            var wait = date - _clock.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                return wait > MaxRetryDelay ? MaxRetryDelay : wait;
            }
        }

        return TransientBackoff(attempt);
    }

    // Exponential backoff: 2s, 4s, 8s, 16s, 32s — capped at MaxRetryDelay.
    private static TimeSpan TransientBackoff(int attempt)
    {
        var backoff = TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
        return backoff > MaxRetryDelay ? MaxRetryDelay : backoff;
    }

    // DNS resolution, socket and TLS handshake failures are transient connectivity problems,
    // not defects — they are retried, never recorded as dashboard errors.
    private static bool IsTransientNetworkError(HttpRequestException exception) =>
        exception is not SecResponseTooLargeException
        && exception.HttpRequestError != HttpRequestError.ConfigurationLimitExceeded
        && exception.InnerException is SocketException or IOException or AuthenticationException;

    private static bool IsResponseBufferLimit(HttpRequestException exception) =>
        exception is SecResponseTooLargeException
        || exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded
        || (
            exception.Message != null
            && exception.Message.Contains("maximum buffer size", StringComparison.OrdinalIgnoreCase)
        );

    // Positive integer MiB that still fits HttpClient's int.MaxValue buffer ceiling (2047);
    // anything else keeps the 256 MiB default.
    private static long ReadMaxResponseBytes(IConfiguration configuration) =>
        int.TryParse(configuration["Sec:MaxResponseMegabytes"], out var megabytes)
        && megabytes > 0
        && megabytes <= int.MaxValue / (1024 * 1024)
            ? megabytes * 1024L * 1024L
            : 256L * 1024 * 1024;

    // SEC's rate-limit response is an HTML page titled "Request Rate Threshold
    // Exceeded" served with a 403 (not a 429). Detect it by body so throttling
    // can be backed off and retried rather than mistaken for a missing resource.
    private static bool IsRateLimitThresholdPage(string body) =>
        !string.IsNullOrEmpty(body)
        && body.Contains("Request Rate Threshold Exceeded", StringComparison.OrdinalIgnoreCase);

    // The SEC Archives are served from S3, which returns these error codes in the
    // body when the requested index object does not exist — the signature of a
    // non-trading day (weekend or market holiday) that legitimately has no filings.
    private static bool IsMissingIndexError(string body) =>
        !string.IsNullOrEmpty(body)
        && (
            body.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase)
            || body.Contains("NoSuchKey", StringComparison.OrdinalIgnoreCase)
        );

    // Reads a response body, transparently decompressing per Content-Encoding. The
    // SEC HttpClient does not enable automatic decompression, yet SEC's S3-backed
    // Archives gzip error bodies even when no Accept-Encoding was requested, so the
    // raw string would be binary garbage. Successful payloads are uncompressed and
    // pass straight through.
    private static async Task<string> ReadDecodedBody(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);

        // Content-Encoding tokens are case-insensitive per RFC 9110, and gzip is also
        // spelled x-gzip — match loosely so a non-trading-day body never slips through
        // undecoded and gets misread as binary garbage.
        bool HasEncoding(string token) =>
            response.Content.Headers.ContentEncoding.Any(e =>
                e.Contains(token, StringComparison.OrdinalIgnoreCase)
            );

        Stream stream = new MemoryStream(bytes);
        if (HasEncoding("gzip"))
            stream = new GZipStream(stream, CompressionMode.Decompress);
        else if (HasEncoding("deflate"))
            stream = new DeflateStream(stream, CompressionMode.Decompress);
        else if (HasEncoding("br"))
            stream = new BrotliStream(stream, CompressionMode.Decompress);

        await using (stream)
        using (var reader = new StreamReader(stream))
        {
            return await reader.ReadToEndAsync(cancellationToken);
        }
    }

    private static List<CompanyInfo> ParseCompaniesFromResponse(CompanyTickersResponse response)
    {
        if (response?.Fields == null || response.Data == null)
            return [];

        // Expected fields: ["cik","name","ticker","exchange"]
        var cikIndex = response.Fields.IndexOf("cik");
        var nameIndex = response.Fields.IndexOf("name");
        var tickerIndex = response.Fields.IndexOf("ticker");
        var exchangeIndex = response.Fields.IndexOf("exchange");

        if (cikIndex == -1 || nameIndex == -1 || tickerIndex == -1)
            return [];

        // Group rows by CIK — the SEC file has one row per ticker,
        // so companies with multiple tickers appear as multiple rows.
        // The first ticker per CIK is the primary.
        var companiesByCik = new Dictionary<string, CompanyInfo>();

        foreach (var row in response.Data)
        {
            if (
                !TryExtractCompanyRow(
                    row,
                    cikIndex,
                    nameIndex,
                    tickerIndex,
                    out var cik,
                    out var name,
                    out var ticker
                )
            )
                continue;

            // EDGAR lists private/pre-listing registrants with exchange-null
            // ticker rows (e.g. SpaceX as "SPCX"). Those symbols are recycled
            // by real instruments, so creating a company from such a row lets
            // price enrichment attach another instrument's data. Skip the row;
            // a registrant with no exchange-listed row is not a listed company.
            var exchange =
                exchangeIndex != -1 && row.Count > exchangeIndex
                    ? row[exchangeIndex]?.ToString()?.Trim()
                    : null;
            if (exchangeIndex != -1 && string.IsNullOrEmpty(exchange))
                continue;

            if (!companiesByCik.TryGetValue(cik, out var company))
            {
                company = new CompanyInfo { Cik = cik, Name = name ?? string.Empty };
                companiesByCik[cik] = company;
            }
            company.Tickers.Add(ticker);
            if (exchange != null)
                company.TickerExchanges.TryAdd(ticker, exchange);
        }

        return companiesByCik.Values.ToList();
    }

    // The registrants whose every row has a blank exchange, the ones ParseCompaniesFromResponse
    // skips entirely; a registrant with any exchange-listed row is not one of them.
    private static List<CompanyInfo> ParseUnlistedRegistrantsFromResponse(
        CompanyTickersResponse response
    )
    {
        if (response?.Fields == null || response.Data == null)
            return [];

        var cikIndex = response.Fields.IndexOf("cik");
        var nameIndex = response.Fields.IndexOf("name");
        var tickerIndex = response.Fields.IndexOf("ticker");
        var exchangeIndex = response.Fields.IndexOf("exchange");
        if (cikIndex == -1 || nameIndex == -1 || tickerIndex == -1 || exchangeIndex == -1)
            return [];

        var unlisted = new Dictionary<string, CompanyInfo>();
        var listedCiks = new HashSet<string>();
        foreach (var row in response.Data)
        {
            if (
                !TryExtractCompanyRow(
                    row,
                    cikIndex,
                    nameIndex,
                    tickerIndex,
                    out var cik,
                    out var name,
                    out var ticker
                )
            )
                continue;

            var exchange =
                row.Count > exchangeIndex ? row[exchangeIndex]?.ToString()?.Trim() : null;
            if (!string.IsNullOrEmpty(exchange))
            {
                listedCiks.Add(cik);
                continue;
            }

            if (!unlisted.TryGetValue(cik, out var company))
            {
                company = new CompanyInfo { Cik = cik, Name = name ?? string.Empty };
                unlisted[cik] = company;
            }
            if (!company.Tickers.Contains(ticker))
                company.Tickers.Add(ticker);
        }

        return unlisted.Values.Where(company => !listedCiks.Contains(company.Cik)).ToList();
    }

    private static bool TryExtractCompanyRow(
        List<object> row,
        int cikIndex,
        int nameIndex,
        int tickerIndex,
        out string cik,
        out string name,
        out string ticker
    )
    {
        cik = null;
        name = null;
        ticker = null;

        if (row.Count <= Math.Max(Math.Max(cikIndex, nameIndex), tickerIndex))
            return false;

        cik = row[cikIndex]?.ToString();
        name = row[nameIndex]?.ToString();
        ticker = row[tickerIndex]?.ToString();

        if (string.IsNullOrEmpty(cik) || string.IsNullOrEmpty(ticker))
            return false;

        return true;
    }

    private static List<FilingData> MapToFilingData(RecentFilings recent, string cik) =>
        MaterializeFilings(ParseFilingRows(recent), cik);

    private static List<FilingData> MaterializeFilings(ParsedFilingRow[] rows, string cik)
    {
        if (rows.Length == 0)
            return [];

        var filings = new List<FilingData>(rows.Length);
        foreach (var row in rows)
            filings.Add(row.ToFilingData(cik));
        return filings;
    }

    private static void AppendFilteredFilings(
        ParsedFilingRow[] rows,
        string cik,
        string edgarForm,
        DateOnly? fromDate,
        DateOnly? toDate,
        HashSet<string> seenAccessions,
        List<FilingData> destination
    )
    {
        foreach (var row in rows)
        {
            // Deduplicate recent-first before applying form/date filters so a stale
            // duplicate in an archive never leaks through when the newer row is filtered out.
            if (!seenAccessions.Add(row.AccessionNumber))
                continue;

            if (MatchesFilingFilter(row.Form, row.FilingDate, edgarForm, fromDate, toDate))
                destination.Add(row.ToFilingData(cik));
        }
    }

    private static ParsedFilingRow[] ParseFilingRows(RecentFilings recent)
    {
        if (recent == null || recent.AccessionNumber.Count == 0)
            return [];

        var rows = new List<ParsedFilingRow>(recent.AccessionNumber.Count);

        for (var i = 0; i < recent.AccessionNumber.Count; i++)
        {
            if (TryParseFilingRowAt(recent, i, out var row))
                rows.Add(row);
        }

        return [.. rows];
    }

    private static bool TryBuildFilingDataAt(
        RecentFilings recent,
        string cik,
        int i,
        out FilingData filing
    )
    {
        if (!TryParseFilingRowAt(recent, i, out var row))
        {
            filing = null;
            return false;
        }

        filing = row.ToFilingData(cik);
        return true;
    }

    private static bool TryParseFilingRowAt(RecentFilings recent, int i, out ParsedFilingRow row)
    {
        row = null;

        // SEC can emit a ragged payload where a secondary array is shorter
        // than AccessionNumber. Skip rows missing a genuinely required field
        // rather than throw, mirroring ParseCompaniesFromResponse's short-row
        // guard. PrimaryDocDescription is an optional human-readable label —
        // SEC routinely omits its trailing empties — so it must not gate
        // ingest; it is indexed defensively below and left null when absent.
        if (
            recent.FilingDate.Count <= i
            || recent.ReportDate.Count <= i
            || recent.Form.Count <= i
            || recent.PrimaryDocument.Count <= i
        )
            return false;

        row = new ParsedFilingRow(
            AccessionNumber: recent.AccessionNumber[i],
            FilingDate: ParseInvariantDateOr(recent.FilingDate[i], DateOnly.MinValue),
            ReportDate: ParseInvariantDateOr(recent.ReportDate[i], DateOnly.MinValue),
            Form: recent.Form[i],
            PrimaryDocument: recent.PrimaryDocument[i],
            Description: i < recent.PrimaryDocDescription.Count
                ? recent.PrimaryDocDescription[i]
                : null,
            Items: i < recent.Items.Count && !string.IsNullOrWhiteSpace(recent.Items[i])
                ? recent.Items[i]
                : null,
            FileNumber: i < recent.FileNumber.Count
            && !string.IsNullOrWhiteSpace(recent.FileNumber[i])
                ? recent.FileNumber[i].Trim()
                : null
        );
        return true;
    }

    // SEC submissions feed dates are ISO yyyy-MM-dd. Parse them culture-independently —
    // under a non-Gregorian host culture (e.g. ar-SA Umm al-Qura) culture-sensitive
    // TryParse fails and every filing would be stamped with the fallback.
    private static DateOnly ParseInvariantDateOr(string text, DateOnly fallback) =>
        DateOnly.TryParse(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out var parsed
        )
            ? parsed
            : fallback;

    private static List<FilingData> FilterFilings(
        List<FilingData> filings,
        string edgarForm,
        DateOnly? fromDate,
        DateOnly? toDate
    )
    {
        return filings
            .Where(f => MatchesFilingFilter(f.Form, f.FilingDate, edgarForm, fromDate, toDate))
            .ToList();
    }

    private static bool MatchesFilingFilter(
        string form,
        DateOnly filingDate,
        string edgarForm,
        DateOnly? fromDate,
        DateOnly? toDate
    ) =>
        (edgarForm == null || form == edgarForm)
        && (!fromDate.HasValue || filingDate >= fromDate.Value)
        && (!toDate.HasValue || filingDate <= toDate.Value);

    private sealed class SubmissionsCacheEntry
    {
        private ParsedMainSubmissions _parsedMain;
        private ParsedFilingRow[] _parsedArchive;

        public SubmissionsCacheEntry(
            string rawJson,
            ParsedMainSubmissions parsedMain = null,
            ParsedFilingRow[] parsedArchive = null
        )
        {
            RawJson = rawJson;
            _parsedMain = parsedMain;
            _parsedArchive = parsedArchive;
        }

        public string RawJson { get; }

        // Parses outside any lock and publishes via lock-free swap so concurrent callers
        // share one immutable representation without holding _submissionsCacheLock during JSON work.
        public ParsedMainSubmissions GetOrParseMain(Func<string, ParsedMainSubmissions> parse)
        {
            var parsed = Volatile.Read(ref _parsedMain);
            if (parsed != null)
                return parsed;

            parsed = parse(RawJson);
            return Interlocked.CompareExchange(ref _parsedMain, parsed, null) ?? parsed;
        }

        public ParsedFilingRow[] GetOrParseArchive(Func<string, ParsedFilingRow[]> parse)
        {
            var parsed = Volatile.Read(ref _parsedArchive);
            if (parsed != null)
                return parsed;

            parsed = parse(RawJson);
            return Interlocked.CompareExchange(ref _parsedArchive, parsed, null) ?? parsed;
        }
    }

    private sealed record ParsedMainSubmissions(
        ParsedFilingRow[] RecentRows,
        ParsedArchiveFile[] ArchiveFiles
    )
    {
        public static readonly ParsedMainSubmissions Empty = new([], []);
    }

    private sealed record ParsedArchiveFile(
        string Name,
        int FilingCount,
        DateOnly FilingFromOrMin,
        DateOnly FilingToOrMax
    );

    private sealed record ParsedFilingRow(
        string AccessionNumber,
        DateOnly FilingDate,
        DateOnly ReportDate,
        string Form,
        string PrimaryDocument,
        string Description,
        string Items,
        string FileNumber
    )
    {
        public FilingData ToFilingData(string cik) =>
            new()
            {
                Cik = cik,
                AccessionNumber = AccessionNumber,
                FilingDate = FilingDate,
                ReportDate = ReportDate,
                Form = Form,
                PrimaryDocument = PrimaryDocument,
                Description = Description,
                DocumentUrl = GetDocumentUrl(cik, AccessionNumber),
                Items = Items,
                FileNumber = FileNumber,
            };
    }

    private static string GetDocumentUrl(string cik, string accessionNumber)
    {
        if (string.IsNullOrEmpty(cik) || string.IsNullOrEmpty(accessionNumber))
        {
            return string.Empty;
        }

        var formattedCik = FormatCik(cik);

        // Official SEC pattern for raw text files
        return $"{FilesBaseUrl}/Archives/edgar/data/{formattedCik}/{accessionNumber}.txt";
    }

    private static string FormatCik(string cik)
    {
        return cik.PadLeft(10, '0');
    }

    private static string BuildUrl(string endpoint)
    {
        return $"{BaseUrl}{endpoint}";
    }

    // Per-file URL uses unpadded CIK and the accession number with dashes removed.
    // Padded CIK works too but triggers a 301 redirect; skip the extra hop.
    private static string BuildArchiveUrl(string cik, string accessionNumber, string suffix) =>
        $"{FilesBaseUrl}/Archives/edgar/data/{cik.TrimStart('0')}/{accessionNumber.Replace("-", string.Empty)}/{suffix}";
}
