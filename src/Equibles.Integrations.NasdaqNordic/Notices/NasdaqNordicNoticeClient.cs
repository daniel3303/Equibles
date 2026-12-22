using System.Net;
using Equibles.Integrations.Common.Http;
using Equibles.Integrations.Common.RateLimiter;

namespace Equibles.Integrations.NasdaqNordic.Notices;

// Plain GETs of the exchange notices Nasdaq publishes for readers: a search over all of them, newest first, and one page
// each. The search has no dates to ask by, so older notices are reached by paging.
public sealed class NasdaqNordicNoticeClient(HttpClient httpClient)
{
    public const int SearchPageSize = 200;

    private static readonly Uri SearchOrigin = new("https://api.news.eu.nasdaq.com");
    private const int MaxBytes = 2_000_000;

    private static readonly IRateLimiter SharedPace = new RateLimiter(1, TimeSpan.FromSeconds(5));

    // What a refusal without a stated wait costs, and the longest stated wait that is believed.
    private static readonly TimeSpan UnstatedPause = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestPause = TimeSpan.FromDays(1);

    // Every client in the process shares one pace for both hosts; tests replace it.
    public IRateLimiter Pace { get; init; } = SharedPace;

    // True while the publisher's own Retry-After runs, when nothing may be asked of either host.
    public bool IsPaused => Pace.IsThrottled;

    public static Uri SearchUrl(NasdaqNordicMarket market, NasdaqNordicCategory board, int start)
    {
        ArgumentNullException.ThrowIfNull(market);
        return new(
            SearchOrigin,
            "/news/query.action?type=json&showAttachments=false&showCnsSpecific=true&showCompany=true"
                + "&countResults=true&displayLanguage=en&language=en&timeZone=CET"
                + $"&dateMask={Uri.EscapeDataString("yyyy-MM-dd HH:mm:ss")}&dir=DESC"
                + $"&limit={SearchPageSize}&start={start}"
                + $"&market={Uri.EscapeDataString(market.NoticeMarket)}"
                + $"&cnscategory={Uri.EscapeDataString(market.NoticeCategory(board))}"
        );
    }

    public async Task<NasdaqNordicNoticeSearchReply> Search(
        NasdaqNordicMarket market,
        NasdaqNordicCategory board,
        int start,
        CancellationToken cancellationToken = default
    ) =>
        NasdaqNordicNoticeParser.ReadSearch(
            await Read(SearchOrigin, SearchUrl(market, board, start), cancellationToken)
        );

    public async Task<NasdaqNordicNoticePage> GetNotice(
        NasdaqNordicNoticeAddress address,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(address);
        return NasdaqNordicNoticeParser.ReadPage(
            await Read(NasdaqNordicNoticeAddress.Origin, address.Uri, cancellationToken)
        );
    }

    private async Task<string> Read(Uri origin, Uri url, CancellationToken cancellationToken)
    {
        await Pace.WaitAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await SameOriginTextReader.Read(
            httpClient,
            origin,
            url,
            MaxBytes,
            timeout.Token,
            onResponse: Heed
        );
    }

    private void Heed(HttpResponseMessage response)
    {
        if (
            response.StatusCode
            is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        )
            return;
        var stated = response.Headers.RetryAfter;
        var pause =
            stated?.Delta
            ?? (stated?.Date is { } date ? date - DateTimeOffset.UtcNow : UnstatedPause);
        if (pause <= TimeSpan.Zero)
            return;
        pause = pause < LongestPause ? pause : LongestPause;
        Pace.PauseFor(pause);
    }
}
