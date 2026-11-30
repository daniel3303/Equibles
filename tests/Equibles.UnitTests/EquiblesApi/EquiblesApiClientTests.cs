using System.Net;
using Equibles.Integrations.EquiblesApi;
using Equibles.Integrations.EquiblesApi.Configuration;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.EquiblesApi;

// The REST answers a self-hosted install reads, in the wire shape the Equibles API sends.
public class EquiblesApiClientTests
{
    private const string BarsPage = """
        {"ticker":"AAPL","currency":"USD","data":[
          {"date":"2026-11-27","open":234.1,"high":236.5,"low":233.8,"close":235.9,"adjustedClose":235.9,"volume":41234567},
          {"date":"2026-11-26","open":232.0,"high":234.7,"low":231.5,"close":234.2,"adjustedClose":234.2,"volume":38123456}
        ],"meta":{"limit":500,"offset":0,"count":2,"hasMore":false}}
        """;

    private readonly StubHttpHandler _handler = new();

    private EquiblesApiClient Client() =>
        new(
            new HttpClient(_handler),
            Options.Create(new EquiblesApiOptions { ApiBaseUrl = "https://api.example.test/" })
        );

    [Fact]
    public async Task Reads_a_page_of_bars_and_the_daily_limit_the_call_left()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            BarsPage,
            ("X-RateLimit-Limit", "100"),
            ("X-RateLimit-Remaining", "97"),
            ("X-RateLimit-Reset", "1796083200")
        );
        var client = Client();

        var bars = await client.GetDailyBars(
            "eq_key",
            "AAPL",
            new DateOnly(2020, 1, 1),
            new DateOnly(2026, 11, 28),
            CancellationToken.None
        );

        bars.Should().HaveCount(2);
        bars[0].Date.Should().Be(new DateOnly(2026, 11, 27));
        bars[0].Close.Should().Be(235.9m);
        bars[0].Volume.Should().Be(41234567);
        client.LastQuota.Limit.Should().Be(100);
        client.LastQuota.Remaining.Should().Be(97);
        client
            .LastQuota.ResetsAt.Should()
            .Be(DateTimeOffset.FromUnixTimeSeconds(1796083200).UtcDateTime);
        var request = _handler.Requests.Single();
        request
            .RequestUri!.ToString()
            .Should()
            .Be(
                "https://api.example.test/v1/stocks/AAPL/prices?startDate=2020-01-01&endDate=2026-11-28&limit=500"
            );
        request.Headers.Authorization!.ToString().Should().Be("Bearer eq_key");
        request.Headers.UserAgent.ToString().Should().StartWith("Equibles-SelfHosted/");
    }

    [Fact]
    public async Task A_used_up_daily_limit_says_when_it_resets()
    {
        _handler.Answer(
            HttpStatusCode.TooManyRequests,
            """{"error":{"code":"rate_limited","message":"Daily limit reached.","status":429}}""",
            ("X-RateLimit-Limit", "100"),
            ("X-RateLimit-Remaining", "0"),
            ("X-RateLimit-Reset", "1796083200")
        );

        var call = () => Client().GetSplits("eq_key", "AAPL", CancellationToken.None);

        var thrown = (await call.Should().ThrowAsync<EquiblesApiException>()).Which;
        thrown.IsQuotaExhausted.Should().BeTrue();
        thrown.Message.Should().Be("Daily limit reached.");
        thrown.ResetsAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1796083200).UtcDateTime);
    }

    // The account's own API and AI assistant use share the daily limit, so the install stops at the reserve.
    [Fact]
    public async Task No_request_is_sent_once_only_the_reserve_is_left()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            BarsPage,
            ("X-RateLimit-Limit", "100"),
            ("X-RateLimit-Remaining", "10"),
            ("X-RateLimit-Reset", "1796083200")
        );
        var client = Client();
        await client.GetDailyBars(
            "eq_key",
            "AAPL",
            new DateOnly(2026, 11, 1),
            new DateOnly(2026, 11, 28),
            CancellationToken.None
        );

        var next = () => client.GetSplits("eq_key", "AAPL", CancellationToken.None);

        (await next.Should().ThrowAsync<EquiblesApiException>())
            .Which.IsQuotaExhausted.Should()
            .BeTrue();
        _handler.Requests.Should().ContainSingle();
    }

    // A proxy or challenge page in front of the API is a failed call the worker retries, never a crash.
    [Fact]
    public async Task An_html_answer_is_a_failed_call()
    {
        _handler.Answer(HttpStatusCode.OK, "<html><body>Just a moment...</body></html>");

        var call = () => Client().GetDividends("eq_key", "AAPL", CancellationToken.None);

        await call.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Dividends_are_read_page_by_page_until_the_last()
    {
        _handler
            .Answer(
                HttpStatusCode.OK,
                """{"data":[{"exDate":"2026-11-10","amountPerShare":0.26,"currency":"USD","paymentDate":"2026-11-14"}],"meta":{"hasMore":true}}"""
            )
            .Answer(
                HttpStatusCode.OK,
                """{"data":[{"exDate":"2026-08-11","amountPerShare":0.26,"currency":"USD"}],"meta":{"hasMore":false}}"""
            );

        var dividends = await Client().GetDividends("eq_key", "AAPL", CancellationToken.None);

        dividends
            .Select(dividend => dividend.ExDate)
            .Should()
            .Equal(new DateOnly(2026, 11, 10), new DateOnly(2026, 8, 11));
        dividends[0].PaymentDate.Should().Be(new DateOnly(2026, 11, 14));
        dividends[1].PaymentDate.Should().BeNull();
        _handler
            .Requests.Select(request => request.RequestUri!.Query)
            .Should()
            .Equal("?limit=500&offset=0", "?limit=500&offset=500");
    }
}
