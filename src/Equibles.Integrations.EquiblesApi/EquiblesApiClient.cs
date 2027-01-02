using System.Globalization;
using System.Net.Http.Headers;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Integrations.EquiblesApi.Contracts;
using Equibles.Integrations.EquiblesApi.Models;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Integrations.EquiblesApi;

// The REST routes a self-hosted install reads. Every call carries the caller's credential (an API key or an access
// token) and spends one request of that account's daily limit.
public class EquiblesApiClient : IEquiblesApiClient
{
    public const int PageSize = 500;

    // The API caps offsets, so past the cap a page repeats; no ticker has this many dividends or splits.
    private const int MaxPages = 20;

    // A market call costs one request for each this many rows it answers.
    internal const int BulkRowsPerRequest = 1_000;

    // What a market's session file costs before this client has read one: a US file holds about 13,000 rows, and no
    // other market's holds more.
    private const int FirstBulkDayCost = 15;

    // From version 1.1 the client reads a daily bar whose open is null.
    internal const string UserAgent =
        "Equibles-SelfHosted/1.1 (+https://github.com/daniel3303/Equibles)";

    private readonly HttpClient _httpClient;
    private readonly EquiblesApiOptions _options;

    public EquiblesApiClient(HttpClient httpClient, IOptions<EquiblesApiOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public EquiblesApiQuota LastQuota { get; private set; }

    public int RequestsSpent { get; private set; }

    private readonly Dictionary<string, int> _lastBulkDayRows = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<EquiblesDailyBar>> GetDailyBars(
        string credential,
        string ticker,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    )
    {
        var page = await GetPriceHistory(credential, ticker, startDate, endDate, cancellationToken);
        return page.Data;
    }

    public Task<EquiblesPriceHistory> GetPriceHistory(
        string credential,
        string ticker,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    ) =>
        Get<EquiblesPriceHistory>(
            credential,
            $"/v1/stocks/{Uri.EscapeDataString(ticker)}/prices?startDate={Day(startDate)}&endDate={Day(endDate)}&limit={PageSize}",
            cancellationToken
        );

    public Task<IReadOnlyList<EquiblesDividend>> GetDividends(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    ) =>
        GetAllPages<EquiblesDividend>(
            credential,
            $"/v1/stocks/{Uri.EscapeDataString(ticker)}/dividends",
            cancellationToken
        );

    public Task<IReadOnlyList<EquiblesSplit>> GetSplits(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    ) =>
        GetAllPages<EquiblesSplit>(
            credential,
            $"/v1/stocks/{Uri.EscapeDataString(ticker)}/splits",
            cancellationToken
        );

    public Task<IReadOnlyList<EquiblesDividend>> GetRetiredDividends(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    ) =>
        GetAllPages<EquiblesDividend>(
            credential,
            $"/v1/stocks/{Uri.EscapeDataString(ticker)}/dividends",
            cancellationToken,
            true
        );

    public Task<IReadOnlyList<EquiblesSplit>> GetRetiredSplits(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    ) =>
        GetAllPages<EquiblesSplit>(
            credential,
            $"/v1/stocks/{Uri.EscapeDataString(ticker)}/splits",
            cancellationToken,
            true
        );

    public Task<EquiblesStockProfile> GetStockProfile(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    ) =>
        Get<EquiblesStockProfile>(
            credential,
            $"/v1/stocks/{Uri.EscapeDataString(ticker)}",
            cancellationToken
        );

    public Task<EquiblesValuation> GetValuation(
        string credential,
        string ticker,
        CancellationToken cancellationToken
    ) =>
        Get<EquiblesValuation>(
            credential,
            $"/v1/stocks/{Uri.EscapeDataString(ticker)}/valuation-multiples",
            cancellationToken
        );

    public async Task<EquiblesBulkDay> GetBulkPrices(
        string credential,
        DateOnly date,
        string market,
        CancellationToken cancellationToken
    )
    {
        var day = await Get<EquiblesBulkDay>(
            credential,
            $"/v1/prices/bulk?date={Day(date)}&market={Uri.EscapeDataString(market)}",
            cancellationToken,
            _lastBulkDayRows.TryGetValue(market, out var rows) ? BulkCost(rows) : FirstBulkDayCost
        );
        // A holiday's empty file says nothing of what the next session's will cost.
        if (day.Data.Count > 0)
            _lastBulkDayRows[market] = day.Data.Count;
        RequestsSpent += BulkCost(day.Data.Count) - 1;
        foreach (var bar in day.Data)
            bar.Date = day.Date;
        return day;
    }

    public async Task<EquiblesPriceAdjustments> GetPriceAdjustments(
        string credential,
        DateOnly date,
        string market,
        CancellationToken cancellationToken
    )
    {
        var day = await Get<EquiblesPriceAdjustments>(
            credential,
            $"/v1/prices/adjustments?date={Day(date)}&market={Uri.EscapeDataString(market)}",
            cancellationToken
        );
        RequestsSpent += BulkCost(day.Data.Count) - 1;
        return day;
    }

    public static int BulkCost(int rows) =>
        Math.Max(1, (rows + BulkRowsPerRequest - 1) / BulkRowsPerRequest);

    // Null when retired is asked and a page is not a retired listing's own (it carries no listing notice).
    private async Task<IReadOnlyList<T>> GetAllPages<T>(
        string credential,
        string path,
        CancellationToken cancellationToken,
        bool retired = false
    )
    {
        var rows = new List<T>();
        for (var pageNumber = 0; pageNumber < MaxPages; pageNumber++)
        {
            var offset = pageNumber * PageSize;
            var page = await Get<EquiblesPage<T>>(
                credential,
                $"{path}?limit={PageSize}&offset={offset}",
                cancellationToken
            );
            if (retired && page.ListingNotice == null)
                return null;
            rows.AddRange(page.Data);
            if (page.Meta?.HasMore != true || page.Data.Count == 0)
                break;
        }
        return rows;
    }

    private async Task<T> Get<T>(
        string credential,
        string pathAndQuery,
        CancellationToken cancellationToken,
        int cost = 1
    )
    {
        // Checked before every request, since one ticker's sync spends several: the account's own API and AI
        // assistant use share the same daily limit. A market call is checked for all it is expected to cost.
        if (LastQuota is { } quota && quota.Remaining - cost < Math.Max(0, _options.QuotaReserve))
            throw new EquiblesApiException(
                429,
                $"{quota.Remaining} requests of the daily limit are left, kept for the account's own use.",
                quota.ResetsAt
            );
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            _options.ApiBaseUrl + pathAndQuery
        );
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        RequestsSpent++;
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        LastQuota = ReadQuota(response) ?? LastQuota;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            // A server-side failure is transient: the worker's error backoff retries it.
            if (status >= 500)
                throw new HttpRequestException(
                    $"Equibles API answered {status}.",
                    null,
                    response.StatusCode
                );
            throw new EquiblesApiException(
                status,
                ErrorMessage(body) ?? $"Equibles API answered {status}.",
                status == 429 ? ResetsAt(response) ?? LastQuota?.ResetsAt : null
            );
        }
        return Parse<T>(body);
    }

    // A proxy or challenge page answers in HTML; that is a failed call to retry, not a crash.
    internal static T Parse<T>(string body)
    {
        try
        {
            return JsonConvert.DeserializeObject<T>(body)
                ?? throw new HttpRequestException("Equibles answered an empty body.");
        }
        catch (JsonException exception)
        {
            throw new HttpRequestException(
                "Equibles answered something other than JSON.",
                exception
            );
        }
    }

    internal static EquiblesApiQuota ReadQuota(HttpResponseMessage response)
    {
        if (
            Header(response, "X-RateLimit-Limit") is not { } limitText
            || Header(response, "X-RateLimit-Remaining") is not { } remainingText
            || !int.TryParse(
                limitText,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var limit
            )
            || !int.TryParse(
                remainingText,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var remaining
            )
        )
            return null;
        return new EquiblesApiQuota(
            limit,
            remaining,
            ResetsAt(response) ?? DateTime.UtcNow.Date.AddDays(1)
        );
    }

    private static DateTime? ResetsAt(HttpResponseMessage response) =>
        long.TryParse(
            Header(response, "X-RateLimit-Reset"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var seconds
        )
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    // The REST error envelope: { error: { code, message, status } }.
    private static string ErrorMessage(string body)
    {
        try
        {
            return JObject.Parse(body)["error"]?["message"]?.Value<string>();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Day(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
