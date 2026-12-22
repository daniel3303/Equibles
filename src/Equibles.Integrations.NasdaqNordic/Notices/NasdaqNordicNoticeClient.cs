using System.Net;
using Equibles.Integrations.Common.Http;
using Equibles.Integrations.Common.RateLimiter;

namespace Equibles.Integrations.NasdaqNordic.Notices;

// Plain GETs of the exchange notices Nasdaq publishes for readers: two feeds of the newest twenty, and one page each.
// The publisher asks for no more than one feed read every thirty seconds, across both feeds.
public sealed class NasdaqNordicNoticeClient(HttpClient httpClient)
{
    private static readonly Uri FeedOrigin = new("https://api.news.eu.nasdaq.com");
    private const int MaxFeedBytes = 1_000_000;
    private const int MaxPageBytes = 2_000_000;

    private static readonly IRateLimiter SharedFeedPace = new RateLimiter(
        1,
        TimeSpan.FromSeconds(45)
    );
    private static readonly IRateLimiter SharedPagePace = new RateLimiter(
        1,
        TimeSpan.FromSeconds(5)
    );

    // What a refusal without a stated wait costs, and the longest stated wait that is believed.
    private static readonly TimeSpan UnstatedPause = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LongestPause = TimeSpan.FromDays(1);

    // Every client in the process shares one pace; tests replace it.
    public IRateLimiter FeedPace { get; init; } = SharedFeedPace;
    public IRateLimiter PagePace { get; init; } = SharedPagePace;

    // True while the publisher's own Retry-After runs, when nothing may be asked of either host.
    public bool IsPaused => FeedPace.IsThrottled || PagePace.IsThrottled;

    public static Uri FeedUrl(NasdaqNordicNoticeFeed feed) =>
        new(
            FeedOrigin,
            feed == NasdaqNordicNoticeFeed.MainMarket
                ? "/news/rss/mainMarketNotices"
                : "/news/rss/firstNorthNotices"
        );

    public async Task<NasdaqNordicNoticeFeedReply> GetFeed(
        NasdaqNordicNoticeFeed feed,
        CancellationToken cancellationToken = default
    ) =>
        NasdaqNordicNoticeParser.ReadFeed(
            await Read(FeedOrigin, FeedUrl(feed), MaxFeedBytes, FeedPace, cancellationToken)
        );

    public async Task<NasdaqNordicNoticePage> GetNotice(
        NasdaqNordicNoticeAddress address,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(address);
        return NasdaqNordicNoticeParser.ReadPage(
            await Read(
                NasdaqNordicNoticeAddress.Origin,
                address.Uri,
                MaxPageBytes,
                PagePace,
                cancellationToken
            )
        );
    }

    private async Task<string> Read(
        Uri origin,
        Uri url,
        int maxBytes,
        IRateLimiter pace,
        CancellationToken cancellationToken
    )
    {
        await pace.WaitAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await SameOriginTextReader.Read(
            httpClient,
            origin,
            url,
            maxBytes,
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
        FeedPace.PauseFor(pause);
        PagePace.PauseFor(pause);
    }
}
