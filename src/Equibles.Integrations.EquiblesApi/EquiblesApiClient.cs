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
    internal const string UserAgent =
        "Equibles-SelfHosted/1.0 (+https://github.com/daniel3303/Equibles)";

    private readonly HttpClient _httpClient;
    private readonly EquiblesApiOptions _options;

    public EquiblesApiClient(HttpClient httpClient, IOptions<EquiblesApiOptions> options)
    {
        _httpClient = httpClient;
        _options = options.Value;
    }

    public EquiblesApiQuota LastQuota { get; private set; }

    public async Task<IReadOnlyList<EquiblesDailyBar>> GetDailyBars(
        string credential,
        string ticker,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken cancellationToken
    )
    {
        var page = await Get<EquiblesPage<EquiblesDailyBar>>(
            credential,
            $"/v1/stocks/{Uri.EscapeDataString(ticker)}/prices?startDate={Day(startDate)}&endDate={Day(endDate)}&limit={PageSize}",
            cancellationToken
        );
        return page.Data;
    }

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

    private async Task<IReadOnlyList<T>> GetAllPages<T>(
        string credential,
        string path,
        CancellationToken cancellationToken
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
            rows.AddRange(page.Data);
            if (page.Meta?.HasMore != true || page.Data.Count == 0)
                break;
        }
        return rows;
    }

    private async Task<T> Get<T>(
        string credential,
        string pathAndQuery,
        CancellationToken cancellationToken
    )
    {
        // Checked before every request, since one ticker's sync spends several: the account's own API and AI
        // assistant use share the same daily limit.
        if (LastQuota is { } quota && quota.Remaining <= Math.Max(0, _options.QuotaReserve))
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
