using System.Net;
using System.Net.Http.Headers;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.NasdaqNordic.Notices;

namespace Equibles.UnitTests.EquityMarkets;

public class NasdaqNordicNoticeClientTests
{
    private static readonly NasdaqNordicNoticeAddress Address = NasdaqNordicNoticeAddress.TryParse(
        "https://view.news.eu.nasdaq.com/view?id=bef400fd3a74370622d2c1a78fecfaed8&lang=en"
    );

    private static string Fixture(string name) =>
        File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "TestAssets",
                "EquityMarkets",
                "NasdaqNordic",
                name
            )
        );

    [Fact]
    public async Task FeedsAndPages_KeepSeparatePaces()
    {
        var host = new Host(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                Fixture(
                    request.RequestUri.Host.StartsWith("api.", StringComparison.Ordinal)
                        ? "rss.firstNorthNotices.xml"
                        : "notice.removal.CPH.html"
                )
            ),
        });
        var (feeds, pages) = (new CountingRateLimiter(), new CountingRateLimiter());
        var client = new NasdaqNordicNoticeClient(new HttpClient(host))
        {
            FeedPace = feeds,
            PagePace = pages,
        };

        await client.GetFeed(NasdaqNordicNoticeFeed.MainMarket);
        await client.GetFeed(NasdaqNordicNoticeFeed.FirstNorth);
        var page = await client.GetNotice(Address);

        page.Headline.Should().Be("Impero A/S - Removal from trading");
        (feeds.Waits, pages.Waits).Should().Be((2, 1));
        host.Asked.Should()
            .Equal(
                "https://api.news.eu.nasdaq.com/news/rss/mainMarketNotices",
                "https://api.news.eu.nasdaq.com/news/rss/firstNorthNotices",
                Address.ToString()
            );
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 600)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null)]
    public async Task ARefusal_PausesBothPaces(HttpStatusCode status, int? retryAfterSeconds)
    {
        var host = new Host(_ =>
        {
            var response = new HttpResponseMessage(status);
            if (retryAfterSeconds is { } seconds)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(
                    TimeSpan.FromSeconds(seconds)
                );
            return response;
        });
        var (feeds, pages) = (new RateLimiter(), new RateLimiter());
        var client = new NasdaqNordicNoticeClient(new HttpClient(host))
        {
            FeedPace = feeds,
            PagePace = pages,
        };

        var read = () => client.GetNotice(Address);

        await read.Should().ThrowAsync<HttpRequestException>();
        (feeds.IsThrottled, pages.IsThrottled, client.IsPaused).Should().Be((true, true, true));
    }

    [Fact]
    public async Task ARedirect_IsNeverFollowed()
    {
        var host = new Host(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://example.com/") },
        });
        var client = new NasdaqNordicNoticeClient(new HttpClient(host))
        {
            FeedPace = new CountingRateLimiter(),
            PagePace = new CountingRateLimiter(),
        };

        var read = () => client.GetFeed(NasdaqNordicNoticeFeed.MainMarket);

        await read.Should().ThrowAsync<HttpRequestException>();
        host.Asked.Should().ContainSingle();
    }

    private sealed class Host(Func<HttpRequestMessage, HttpResponseMessage> answer)
        : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Asked.Add(request.RequestUri.AbsoluteUri);
            var response = answer(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
