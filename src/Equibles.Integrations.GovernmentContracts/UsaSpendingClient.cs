using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Common.Retry;
using Equibles.Integrations.GovernmentContracts.Contracts;
using Equibles.Integrations.GovernmentContracts.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Equibles.Integrations.GovernmentContracts;

[Service(ServiceLifetime.Scoped, typeof(IUsaSpendingClient))]
public class UsaSpendingClient : IUsaSpendingClient
{
    private const string SearchUrl = "https://api.usaspending.gov/api/v2/search/spending_by_award/";
    private const string RecipientProfileUrlBase = "https://api.usaspending.gov/api/v2/recipient/";
    private const string BulkDownloadUrl =
        "https://api.usaspending.gov/api/v2/bulk_download/awards/";
    private const string DownloadStatusUrl =
        "https://api.usaspending.gov/api/v2/download/status?file_name=";

    // USAspending's front-end intermittently accepts a connection and then closes it without
    // a response ("empty reply", surfaced by .NET as "the response ended prematurely") — in a
    // measured prod episode 40–60% of requests on the IPv4 path died this way while the
    // IPv6 path was clean, so it's per-BACKEND roulette behind their load balancer, not a
    // sick API. Requests here go out on a fresh connection each time (see PostQuery), which
    // makes every attempt an independent re-roll: at even 50% backend loss, six retries take a
    // page's failure odds to under 1%, so patience beyond that buys little — while during a
    // total-loss spell a shorter ladder (~2min: 2+4+8+16+32+64s) fails the cycle promptly and
    // lets the worker's own backoff re-enter. The scan checkpoint keeps every completed
    // window, so nothing re-runs after a mid-cycle abort.
    private const int MaxRetries = 6;

    // The API returns at most 100 rows/page.
    private const int PageSize = 100;

    // Offset pagination degrades sharply with depth (measured against the live API:
    // page 1 ≈ 1.5s, page 25 ≈ 41s, page 50 ≈ 55s, page 90 drops the connection
    // mid-body — a deterministic "response ended prematurely", not a blip). Results
    // are sorted by award amount descending, so instead of paging deep the client
    // pages at most this many pages, then tightens the band's upper amount bound to
    // the smallest amount fetched and restarts from page 1 — every request stays
    // shallow. A fresh band costs one slow query (~45–60s while the server builds
    // its filter cache) and then ~1–2s per page, well inside the request timeout.
    private const int MaxPagesPerBand = 10;

    // Hard per-band ceiling — the API refuses to paginate past the 10,000th record.
    // The cursor only pages past MaxPagesPerBand while stuck on a run of awards tied
    // at the exact same amount (the upper bound can't tighten), so reaching this
    // means 10,000+ same-amount awards in the window; FetchWindow then bisects the
    // date range so the tie run lands in smaller windows.
    private const int MaxPages = 100;

    // Federal procurement contract award types (excludes grants/loans/other assistance).
    private static readonly string[] ContractAwardTypeCodes = ["A", "B", "C", "D"];

    private static readonly TimeSpan DownloadTimeLimit = TimeSpan.FromMinutes(30);

    // Contract subawards (subcontracts), as opposed to "grant" subawards under assistance.
    private static readonly string[] SubcontractAwardTypes = ["procurement"];

    // The levels a recipient id is qualified with: child of a corporate family, parent, standalone recipient.
    private static readonly string[] RecipientLevels = ["C", "P", "R"];

    private static readonly string[] RequestFields =
    [
        "Award ID",
        "Recipient Name",
        "recipient_id",
        "Award Amount",
        "Total Outlays",
        "Awarding Agency",
        "Contract Award Type",
        "Base Obligation Date",
        "Start Date",
        "End Date",
        "Last Modified Date",
        "NAICS",
        "PSC",
        "Description",
    ];

    private static readonly IRateLimiter RateLimiter = new Common.RateLimiter.RateLimiter(
        maxRequests: 10,
        timeWindow: TimeSpan.FromSeconds(1)
    );

    private readonly HttpClient _httpClient;
    private readonly ILogger<UsaSpendingClient> _logger;

    public UsaSpendingClient(HttpClient httpClient, ILogger<UsaSpendingClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        // .NET sends no User-Agent by default; identify ourselves to the federal API like
        // every other integration does (SEC EDGAR outright bans anonymous clients).
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Equibles/1.0 (+https://equibles.com)"
        );
    }

    public async Task<List<UsaSpendingAwardRecord>> GetContractAwards(
        DateOnly startDate,
        DateOnly endDate,
        decimal minimumAmount,
        CancellationToken cancellationToken = default
    )
    {
        var results = new List<UsaSpendingAwardRecord>();
        // Amount-band resets re-fetch awards tied at the boundary amount (the upper
        // bound is inclusive), so duplicates are dropped here by the award's
        // globally-unique id rather than surfacing to callers.
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        await FetchWindow(
            startDate,
            endDate,
            minimumAmount,
            initialUpperBound: null,
            results,
            seenIds,
            cancellationToken
        );
        return results;
    }

    public async Task<UsaSpendingRecipientProfile> GetRecipientProfile(
        string recipientId,
        CancellationToken cancellationToken = default
    )
    {
        var url = RecipientProfileUrlBase + Uri.EscapeDataString(recipientId) + "/";
        string content;
        try
        {
            content = await SendWithRetry(
                async () =>
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Accept.Add(
                        new MediaTypeWithQualityHeaderValue("application/json")
                    );
                    // Same fresh-connection rule as PostQuery — the sick-backend roulette
                    // lives in front of the whole API, not one endpoint.
                    request.Headers.ConnectionClose = true;
                    return await _httpClient.SendAsync(request, cancellationToken);
                },
                cancellationToken,
                profileRecipientId: recipientId
            );
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // 404 is the endpoint's "no such recipient / no profile" answer, not a fault —
            // rethrowing would fail the import window over a recipient that simply has no
            // corporate-family record.
            return null;
        }

        return content == null
            ? null
            : JsonConvert.DeserializeObject<UsaSpendingRecipientProfile>(content);
    }

    public async Task<UsaSpendingRecipientProfile> GetRecipientProfileByUei(
        string uei,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(uei))
            return null;
        uei = uei.Trim().ToUpperInvariant();
        var recipient = RecipientHash(uei);
        // A child-level profile carries the corporate family; an entity that is only ever a
        // parent or stands alone has no child level.
        foreach (var level in RecipientLevels)
        {
            var profile = await GetRecipientProfile(recipient + "-" + level, cancellationToken);
            // The id is derived, so the answer has to confirm it names this entity.
            if (
                profile != null
                && string.Equals(profile.Uei, uei, StringComparison.OrdinalIgnoreCase)
            )
                return profile;
        }

        return null;
    }

    /// <summary>
    /// USAspending's recipient id for an entity: the MD5 of "UEI-" and the unique entity id,
    /// written as a UUID (checked against every profile its recipient search returned for
    /// 3,679 entities). Deriving it avoids that search, which takes about ten seconds a call.
    /// </summary>
    private static string RecipientHash(string uei)
    {
        var hex = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes("UEI-" + uei)));
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    public async Task<UsaSpendingDownload> RequestSubawardDownload(
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken = default
    )
    {
        var json = JsonConvert.SerializeObject(
            new
            {
                filters = new
                {
                    // Subawards only: without prime award types the download holds no prime award files.
                    sub_award_types = SubcontractAwardTypes,
                    // For subawards this is the subaward's own action date. "last_modified_date" is not
                    // the report's: a day of it returned reports last changed years earlier.
                    date_type = "action_date",
                    date_range = new
                    {
                        start_date = FormatDate(startDate),
                        end_date = FormatDate(endDate),
                    },
                    agencies = new[]
                    {
                        new
                        {
                            type = "awarding",
                            tier = "toptier",
                            name = "All",
                        },
                    },
                },
                file_format = "csv",
            }
        );
        var content = await SendWithRetry(
            async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, BulkDownloadUrl);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.ConnectionClose = true;
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                return await _httpClient.SendAsync(request, cancellationToken);
            },
            cancellationToken
        );
        return Download(content);
    }

    public async Task<UsaSpendingDownload> GetDownloadStatus(
        string fileName,
        CancellationToken cancellationToken = default
    )
    {
        var url = DownloadStatusUrl + Uri.EscapeDataString(fileName);
        var content = await SendWithRetry(
            async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.ConnectionClose = true;
                return await _httpClient.SendAsync(request, cancellationToken);
            },
            cancellationToken
        );
        return Download(content);
    }

    private static UsaSpendingDownload Download(string content) =>
        JsonConvert.DeserializeObject<UsaSpendingDownload>(content)
        ?? throw new InvalidDataException("USAspending answered a download request with no body.");

    public async Task DownloadFile(
        string fileUrl,
        Stream destination,
        CancellationToken cancellationToken = default
    )
    {
        for (var attempt = 0; ; attempt++)
        {
            await RateLimiter.WaitAsync(cancellationToken);
            // The client's timeout stops at the headers so it cannot bound a file of hundreds of
            // megabytes; this bounds the whole transfer, so a stalled body cannot hold the worker.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DownloadTimeLimit);
            try
            {
                // A retry starts the copy over, so a file cut short mid-body is never kept.
                destination.SetLength(0);
                using var request = new HttpRequestMessage(HttpMethod.Get, fileUrl);
                using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    limit.Token
                );
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
                await body.CopyToAsync(destination, limit.Token);
                return;
            }
            catch (Exception ex)
                when (ex is HttpRequestException or IOException or OperationCanceledException
                    && !cancellationToken.IsCancellationRequested
                )
            {
                // A transfer over its limit surfaces as a cancellation the caller would read as shutdown.
                if (attempt >= MaxRetries)
                    throw new HttpRequestException(
                        "USAspending download failed after exhausting retries",
                        ex
                    );
                var delay = ExponentialBackoff(attempt);
                _logger.LogWarning(
                    ex,
                    "USAspending download failed ({Error}), retrying in {Delay}s (attempt {Attempt}/{Max})",
                    ex.Message,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                );
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Fetches every award in the window with amount in [<paramref name="minimumAmount"/>,
    /// <paramref name="initialUpperBound"/>] using an amount-descending cursor: page at most
    /// <see cref="MaxPagesPerBand"/> shallow pages, then restart from page 1 with the upper
    /// bound tightened to the smallest amount fetched. Completeness holds by induction —
    /// results sort by amount descending, so everything above the new bound is already
    /// fetched, and the inclusive bound re-covers ties at the boundary (deduplicated by id).
    /// The cursor only pages deeper while stalled on a same-amount tie run; a run too long
    /// even for that (<see cref="MaxPages"/>) bisects the date range instead.
    /// </summary>
    private async Task FetchWindow(
        DateOnly startDate,
        DateOnly endDate,
        decimal minimumAmount,
        decimal? initialUpperBound,
        List<UsaSpendingAwardRecord> results,
        HashSet<string> seenIds,
        CancellationToken cancellationToken
    )
    {
        var startStr = FormatDate(startDate);
        var endStr = FormatDate(endDate);
        var upperBound = initialUpperBound;

        for (var page = 1; ; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var body = BuildRequestBody(startStr, endStr, minimumAmount, upperBound, page);
            var response = await PostQuery(body, cancellationToken);

            foreach (var record in response.Results)
            {
                if (record.GeneratedInternalId == null || seenIds.Add(record.GeneratedInternalId))
                {
                    results.Add(record);
                }
            }

            if (response.PageMetadata is not { HasNext: true })
            {
                return;
            }

            if (response.Results.Count == 0)
            {
                // hasNext on an empty page is a server contradiction; stop rather
                // than loop on it forever.
                _logger.LogWarning(
                    "USAspending window {Start}..{End} returned an empty page {Page} with hasNext=true; stopping",
                    startStr,
                    endStr,
                    page
                );
                return;
            }

            // Sorted by amount descending, so the last row carries the smallest
            // amount fetched so far. The API's award_amounts validator only accepts
            // whole-dollar values — any fractional bound is a 422 ("'x.51' is not a
            // valid type (dictionary)") — so the cursor's next inclusive upper bound
            // is the floor rounded UP to a whole dollar: everything between the floor
            // and its ceiling is re-covered by the next band and deduplicated, so
            // nothing is lost. The reset requires the CEILED value to strictly
            // decrease — a run of awards within the same dollar rides the tie-run
            // continuation below instead of looping on an unchanged bound.
            var floor = response.Results[^1].Amount;
            var nextUpperBound = floor.HasValue ? decimal.Ceiling(floor.Value) : (decimal?)null;

            if (
                page >= MaxPagesPerBand
                && nextUpperBound.HasValue
                && nextUpperBound.Value < (upperBound ?? decimal.MaxValue)
            )
            {
                upperBound = nextUpperBound.Value;
                page = 0; // restart the band shallow; the for-loop increments to 1
                continue;
            }

            if (page >= MaxPages)
            {
                if (startDate < endDate)
                {
                    // 10,000+ awards tied at one amount (or amount-less rows) in this
                    // window — the cursor can't advance, so split the dates and let each
                    // half re-cover the tie run; overlap is deduplicated by award id.
                    var mid = startDate.AddDays((endDate.DayNumber - startDate.DayNumber) / 2);
                    _logger.LogInformation(
                        "USAspending window {Start}..{End} has an unpageable tie run at <= {Upper}; "
                            + "bisecting at {Mid}",
                        startStr,
                        endStr,
                        upperBound,
                        FormatDate(mid)
                    );
                    await FetchWindow(
                        startDate,
                        mid,
                        minimumAmount,
                        upperBound,
                        results,
                        seenIds,
                        cancellationToken
                    );
                    await FetchWindow(
                        mid.AddDays(1),
                        endDate,
                        minimumAmount,
                        upperBound,
                        results,
                        seenIds,
                        cancellationToken
                    );
                    return;
                }

                // A single day with 10,000+ awards at the exact same amount cannot be
                // enumerated through this endpoint at all; log the truncation loudly.
                _logger.LogWarning(
                    "USAspending single-day window {Start} (>= ${Min}) still has results after "
                        + "{MaxPages} pages tied at <= {Upper} ({Count} awards fetched so far); "
                        + "remaining ties are unreachable through this endpoint",
                    startStr,
                    minimumAmount,
                    MaxPages,
                    upperBound,
                    results.Count
                );
                return;
            }
        }
    }

    private static object BuildRequestBody(
        string startDate,
        string endDate,
        decimal minimumAmount,
        decimal? maximumAmount,
        int page
    )
    {
        // Both amount bounds are INCLUSIVE (verified against the live API: the counts of
        // [a,b] and [b,∞) overlap by exactly the count of [b,b]) — the amount cursor
        // relies on that to re-cover awards tied at the boundary instead of losing them.
        object[] awardAmounts = maximumAmount.HasValue
            ? [new { lower_bound = minimumAmount, upper_bound = maximumAmount.Value }]
            : [new { lower_bound = minimumAmount }];

        return new
        {
            filters = new
            {
                award_type_codes = ContractAwardTypeCodes,
                // date_type is NOT optional. Omit it and USAspending defaults the window to
                // period-of-performance OVERLAP — every contract merely IN FORCE on those dates —
                // which is neither what the scan means nor a size it can enumerate: measured
                // against the live API, a single day at the $1M floor returned 118,159 awards
                // (~1,180 pages, and near-identical for every date tried, the tell that the
                // window wasn't filtering at all) versus 169 with action_date. The scan's cursor
                // and checkpoint are both keyed on the award ACTION date, so say so explicitly.
                time_period = new[]
                {
                    new
                    {
                        start_date = startDate,
                        end_date = endDate,
                        date_type = "action_date",
                    },
                },
                award_amounts = awardAmounts,
            },
            fields = RequestFields,
            page,
            limit = PageSize,
            sort = "Award Amount",
            order = "desc",
            subawards = false,
        };
    }

    private async Task<UsaSpendingAwardResponse> PostQuery(
        object body,
        CancellationToken cancellationToken
    )
    {
        var json = JsonConvert.SerializeObject(body);
        var content = await SendWithRetry(
            async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, SearchUrl);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                // One fresh connection per request, never a pooled one. Some backends behind
                // USAspending's IPv4 load balancer accept a connection and then close it on
                // the first request ("empty reply"); a pooled connection pins us to whichever
                // backend we drew, so once the pool holds a sick one every retry dies the same
                // way — measured in prod as a whole retry ladder failing while fresh-connection
                // probes of the identical query passed ~50%. Closing per request makes each
                // attempt an independent draw, which is what makes the retry ladder above
                // effective. The TLS handshake cost is noise at this client's request rate.
                request.Headers.ConnectionClose = true;
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                return await _httpClient.SendAsync(request, cancellationToken);
            },
            cancellationToken
        );

        var response =
            JsonConvert.DeserializeObject<UsaSpendingAwardResponse>(content)
            ?? new UsaSpendingAwardResponse();
        // A page with "results": null overwrites the model's default empty list with null;
        // restore the non-null invariant so callers can read Results without a guard.
        response.Results ??= [];
        return response;
    }

    private async Task<string> SendWithRetry(
        Func<Task<HttpResponseMessage>> sendRequest,
        CancellationToken cancellationToken,
        string profileRecipientId = null
    )
    {
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            await RateLimiter.WaitAsync(cancellationToken);

            HttpResponseMessage response;
            try
            {
                response = await sendRequest();
            }
            catch (Exception ex)
                when (ex is HttpRequestException or TaskCanceledException
                    && attempt < MaxRetries
                    && !cancellationToken.IsCancellationRequested
                )
            {
                // A transport-level failure — connection reset, DNS blip, TLS error or a request
                // timeout — throws here and never reaches the status-code checks below. Without this
                // a momentary network hiccup fails the whole import window (and, repeated across every
                // window, floods the error log); retry it with the same backoff a 5xx gets.
                var delay = ExponentialBackoff(attempt);
                _logger.LogWarning(
                    ex,
                    "USAspending request failed ({Error}), retrying in {Delay}s (attempt {Attempt}/{Max})",
                    ex.Message,
                    delay.TotalSeconds,
                    attempt + 1,
                    MaxRetries
                );
                await Task.Delay(delay, cancellationToken);
                continue;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Only reachable once the retry filter above stops matching, i.e. on the
                // final attempt: an HttpClient timeout (not our token) surfaces as
                // TaskCanceledException, which the import loop and the worker's report
                // gate both treat as shutdown — a persistent-timeout outage would back
                // off silently forever and never reach the Errors page. Map it to the
                // transport failure it actually is.
                throw new HttpRequestException(
                    "USAspending request timed out after exhausting retries",
                    ex
                );
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRetries)
                {
                    var delay = ExponentialBackoff(attempt);
                    _logger.LogWarning(
                        "USAspending rate limited (429), retrying in {Delay}s (attempt {Attempt}/{Max})",
                        delay.TotalSeconds,
                        attempt + 1,
                        MaxRetries
                    );
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                if ((int)response.StatusCode >= 500 && attempt < MaxRetries)
                {
                    var delay = ExponentialBackoff(attempt);
                    _logger.LogWarning(
                        "USAspending server error ({StatusCode}), retrying in {Delay}s (attempt {Attempt}/{Max})",
                        (int)response.StatusCode,
                        delay.TotalSeconds,
                        attempt + 1,
                        MaxRetries
                    );
                    await Task.Delay(delay, cancellationToken);
                    continue;
                }

                // The recipient endpoint reports an absent profile as 400, including for
                // recipient IDs returned by award search. Other validation failures stay faults.
                if (
                    response.StatusCode == HttpStatusCode.BadRequest
                    && profileRecipientId != null
                    && IsMissingRecipient(
                        await response.Content.ReadAsStringAsync(cancellationToken),
                        profileRecipientId
                    )
                )
                    return null;

                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(cancellationToken);
            }
        }

        throw new HttpRequestException("Max retries exceeded for USAspending API request");
    }

    private static bool IsMissingRecipient(string content, string recipientId)
    {
        try
        {
            var error = JsonConvert.DeserializeObject<RecipientError>(content);
            return error?.Detail == $"Recipient ID not found: '{recipientId}'.";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class RecipientError
    {
        public string Detail { get; set; }
    }

    // Thin forwarder so reflection-based backoff tests can find the method.
    private static TimeSpan ExponentialBackoff(int attempt) => RetryBackoff.Exponential(attempt);

    // USAspending expects Gregorian ISO dates; InvariantCulture keeps the format
    // stable on non-Gregorian threads.
    private static string FormatDate(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
