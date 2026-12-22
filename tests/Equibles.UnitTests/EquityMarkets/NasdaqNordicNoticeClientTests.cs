using System.Net;
using System.Net.Http.Headers;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.NasdaqNordic;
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
    public async Task SearchesAndPages_ShareOnePace()
    {
        var host = new Host(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                Fixture(
                    request.RequestUri.Host.StartsWith("api.", StringComparison.Ordinal)
                        ? "notice-search.STO.main-market.json"
                        : "notice.removal.CPH.html"
                )
            ),
        });
        var pace = new CountingRateLimiter();
        var client = new NasdaqNordicNoticeClient(new HttpClient(host)) { Pace = pace };

        await client.Search(NasdaqNordicMarket.Helsinki, NasdaqNordicCategory.MainMarket, 0);
        await client.Search(NasdaqNordicMarket.Copenhagen, NasdaqNordicCategory.FirstNorth, 200);
        var page = await client.GetNotice(Address);

        page.Headline.Should().Be("Impero A/S - Removal from trading");
        pace.Waits.Should().Be(3);
        host.Asked.Should().HaveCount(3);
        host.Asked[0]
            .Should()
            .StartWith("https://api.news.eu.nasdaq.com/news/query.action?type=json&")
            .And.EndWith(
                "&dir=DESC&limit=200&start=0&market=NASDAQ%20OMX%20Helsinki%20Oy&cnscategory=Announcement%20from%20the%20exchange"
            );
        host.Asked[1]
            .Should()
            .EndWith(
                "&start=200&market=NASDAQ%20OMX%20Copenhagen%20A%2FS&cnscategory=First%20North%20Growth%20Market%20-%20Equities"
            );
        host.Asked[2].Should().Be(Address.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 600)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null)]
    public async Task ARefusal_PausesEveryRequest(HttpStatusCode status, int? retryAfterSeconds)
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
        var pace = new RateLimiter();
        var client = new NasdaqNordicNoticeClient(new HttpClient(host)) { Pace = pace };

        var read = () => client.GetNotice(Address);

        await read.Should().ThrowAsync<HttpRequestException>();
        (pace.IsThrottled, client.IsPaused).Should().Be((true, true));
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
            Pace = new CountingRateLimiter(),
        };

        var read = () =>
            client.Search(NasdaqNordicMarket.Stockholm, NasdaqNordicCategory.MainMarket, 0);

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
