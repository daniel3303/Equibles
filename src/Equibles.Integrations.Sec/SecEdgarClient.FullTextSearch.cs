using System.Globalization;
using System.Net;
using System.Text.Json;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient : ISecFullTextSearchClient
{
    /// <summary>The hits SEC returns on every page but the last.</summary>
    public const int SearchPageSize = 100;

    private const string SearchUrl = "https://efts.sec.gov/LATEST/search-index";
    private const int RefusalExcerptLength = 200;

    public async Task<SecFullTextSearchPage> SearchFilings(
        SecFullTextSearchQuery query,
        int offset,
        CancellationToken cancellationToken = default
    )
    {
        using var stopOrCaller = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _hostStopping
        );
        var body = await SendSearch(BuildSearchUrl(query, offset), stopOrCaller.Token);
        try
        {
            using var answer = JsonDocument.Parse(body);
            return ParseSearchPage(answer.RootElement, query, offset);
        }
        catch (JsonException exception)
        {
            throw new SecSearchIncompleteException("it is not JSON", innerException: exception);
        }
    }

    internal static string BuildSearchUrl(SecFullTextSearchQuery query, int offset)
    {
        var url =
            $"{SearchUrl}?q={Uri.EscapeDataString($"\"{query.Phrase}\"")}"
            + $"&forms={Uri.EscapeDataString(string.Join(',', query.RootForms))}"
            + $"&dateRange=custom&startdt={SearchDay(query.From)}&enddt={SearchDay(query.Through)}";
        return offset == 0
            ? url
            : url + string.Create(CultureInfo.InvariantCulture, $"&from={offset}");
    }

    // One attempt, behind every other SEC request. The retries of the shared path would go on asking
    // a search that refuses or fails.
    private async Task<string> SendSearch(string url, CancellationToken cancellationToken)
    {
        var waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        await _rateLimiter.WaitAsync(urgent: false, cancellationToken);
        using var response = await _httpClient.SendAsync(
            SecRequestTiming.Get(url, waitStarted),
            cancellationToken
        );
        var body = await ReadDecodedBody(response, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            // Both are SEC's block of this address, which covers every SEC host.
            if (
                response.StatusCode == HttpStatusCode.TooManyRequests
                || IsRateLimitThresholdPage(body)
            )
            {
                var pause = GetRateLimitPause(response);
                _rateLimiter.PauseFor(pause);
                await _rateLimitNotifier.RateLimited(pause, url);
            }
            throw new SecSearchRefusedException(
                response.StatusCode,
                body.Length > RefusalExcerptLength ? body[..RefusalExcerptLength] : body
            );
        }
        response.EnsureSuccessStatusCode();
        if (!_rateLimiter.IsThrottled)
            await _rateLimitNotifier.Reachable(url);
        return body;
    }

    internal static SecFullTextSearchPage ParseSearchPage(
        JsonElement root,
        SecFullTextSearchQuery query,
        int offset
    )
    {
        int? stated = null;
        try
        {
            var total = root.GetProperty("hits").GetProperty("total");
            stated = total.GetProperty("value").GetInt32();
            if (!IsQuerySent(root.GetProperty("query"), query, offset))
                throw new SecSearchIncompleteException("it answers another query", stated);
            if (
                root.GetProperty("timed_out").GetBoolean()
                || root.GetProperty("_shards").GetProperty("failed").GetInt32() != 0
            )
                throw new SecSearchIncompleteException("the search timed out", stated);
            if (total.GetProperty("relation").GetString() != "eq")
                throw new SecSearchIncompleteException("its total is not exact", stated);
            var hits = root.GetProperty("hits")
                .GetProperty("hits")
                .EnumerateArray()
                .Select(ParseSearchHit)
                .ToList();
            return new(stated.Value, hits);
        }
        catch (Exception exception)
            when (exception is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new SecSearchIncompleteException("a field is missing", stated, exception);
        }
    }

    // SEC echoes the query it ran. One with another filter searched other filings, however well its
    // pages add up.
    private static bool IsQuerySent(JsonElement echo, SecFullTextSearchQuery query, int offset)
    {
        var sent = JsonSerializer.SerializeToElement(
            new
            {
                @bool = new
                {
                    must = new[] { new { match_phrase = new { doc_text = query.Phrase } } },
                    must_not = Array.Empty<string>(),
                    should = Array.Empty<string>(),
                    filter = new object[]
                    {
                        new { terms = new { root_forms = query.RootForms } },
                        new
                        {
                            range = new
                            {
                                file_date = new
                                {
                                    gte = SearchDay(query.From),
                                    lte = SearchDay(query.Through),
                                },
                            },
                        },
                    },
                },
            }
        );
        return JsonElement.DeepEquals(echo.GetProperty("query"), sent)
            && echo.GetProperty("from").GetInt32() == offset
            && echo.GetProperty("size").GetInt32() == SearchPageSize;
    }

    private static SecFullTextSearchHit ParseSearchHit(JsonElement hit)
    {
        var source = hit.GetProperty("_source");
        var ciks = source
            .GetProperty("ciks")
            .EnumerateArray()
            .Select(cik => cik.GetString()?.TrimStart('0'))
            .ToList();
        var (id, accession, form) = (
            hit.GetProperty("_id").GetString(),
            source.GetProperty("adsh").GetString(),
            source.GetProperty("form").GetString()
        );
        if (
            string.IsNullOrEmpty(id)
            || string.IsNullOrEmpty(accession)
            || string.IsNullOrEmpty(form)
            || ciks.Count == 0
            || ciks.Any(string.IsNullOrEmpty)
        )
            throw new FormatException("A search hit lacks its key, form or CIK.");
        var filedOn = DateOnly.ParseExact(
            source.GetProperty("file_date").GetString() ?? string.Empty,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture
        );
        return new(id, accession, filedOn, form, ciks);
    }

    private static string SearchDay(DateOnly day) =>
        day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
