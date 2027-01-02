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
        request.Headers.UserAgent.ToString().Should().StartWith("Equibles-SelfHosted/1.1 ");
    }

    // The account serves null for an opening price it withholds, on a listing's history and in the market's daily file.
    [Fact]
    public async Task A_withheld_open_is_read_as_null()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            """{"data":[{"date":"2026-11-27","open":null,"high":236.5,"low":233.8,"close":235.9,"adjustedClose":235.9,"volume":41234567}]}"""
        );
        _handler.Answer(
            HttpStatusCode.OK,
            """{"date":"2026-11-27","data":[{"ticker":"AAPL","currency":"USD","open":null,"high":236.5,"low":233.8,"close":235.9,"adjustedClose":235.9,"volume":41234567}]}"""
        );
        var client = Client();
        var day = new DateOnly(2026, 11, 27);

        var bar = (
            await client.GetDailyBars("eq_key", "AAPL", day, day, CancellationToken.None)
        ).Single();
        var bulk = (
            await client.GetBulkPrices("eq_key", day, "US", CancellationToken.None)
        ).Data.Single();

        bar.Open.Should().BeNull();
        (bar.High, bar.Low, bar.Close, bar.Volume).Should().Be((236.5m, 233.8m, 235.9m, 41234567L));
        bulk.Open.Should().BeNull();
        bulk.Close.Should().Be(235.9m);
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

    // A market file costs about 14 requests, so the reserve is checked for all of it before it is sent.
    [Fact]
    public async Task A_market_file_that_would_dip_into_the_reserve_is_not_requested()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            BarsPage,
            ("X-RateLimit-Limit", "100000"),
            ("X-RateLimit-Remaining", "20"),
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

        var file = () =>
            client.GetBulkPrices(
                "eq_key",
                new DateOnly(2026, 11, 27),
                "US",
                CancellationToken.None
            );

        (await file.Should().ThrowAsync<EquiblesApiException>())
            .Which.IsQuotaExhausted.Should()
            .BeTrue();
        _handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_market_file_dates_its_rows_and_costs_a_request_for_each_thousand()
    {
        var rows = string.Join(
            ",",
            Enumerable
                .Range(0, 2_500)
                .Select(index =>
                    $$"""{"ticker":"T{{index}}","currency":"USD","open":1.0,"high":1.2,"low":0.9,"close":1.1,"adjustedClose":1.1,"volume":100}"""
                )
        );
        _handler.Answer(
            HttpStatusCode.OK,
            $$"""{"date":"2026-11-27","market":"US","count":2500,"data":[{{rows}}]}"""
        );
        var client = Client();

        var file = await client.GetBulkPrices(
            "eq_key",
            new DateOnly(2026, 11, 27),
            "US",
            CancellationToken.None
        );

        file.Data.Should().HaveCount(2_500);
        file.Data[0].Ticker.Should().Be("T0");
        file.Data.Should().OnlyContain(bar => bar.Date == new DateOnly(2026, 11, 27));
        client.RequestsSpent.Should().Be(3);
        _handler
            .Requests.Single()
            .RequestUri!.ToString()
            .Should()
            .Be("https://api.example.test/v1/prices/bulk?date=2026-11-27&market=US");
    }

    // Another market's file and adjustments are asked by its country code, and its rows name each listing MIC:TICKER.
    [Fact]
    public async Task Another_markets_file_and_adjustments_are_asked_by_its_country_code()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            """{"date":"2026-11-27","market":"GB","count":1,"data":[{"ticker":"XLON:VOD","exchange":"XLON","currency":"GBP","open":1.0215,"high":1.0435,"low":1.0215,"close":1.0395,"adjustedClose":1.0395,"volume":43722508}]}"""
        );
        _handler.Answer(HttpStatusCode.OK, """{"date":"2026-11-27","count":0,"data":[]}""");
        var client = Client();

        var file = await client.GetBulkPrices(
            "eq_key",
            new DateOnly(2026, 11, 27),
            "GB",
            CancellationToken.None
        );
        await client.GetPriceAdjustments(
            "eq_key",
            new DateOnly(2026, 11, 27),
            "GB",
            CancellationToken.None
        );

        (file.Data.Single().Ticker, file.Data.Single().Currency).Should().Be(("XLON:VOD", "GBP"));
        _handler
            .Requests.Select(request => request.RequestUri!.PathAndQuery)
            .Should()
            .Equal(
                "/v1/prices/bulk?date=2026-11-27&market=GB",
                "/v1/prices/adjustments?date=2026-11-27&market=GB"
            );
    }

    // A retired ticker's history comes with the notice of what became of it, beside the page's bars.
    [Fact]
    public async Task A_retired_tickers_history_carries_its_listing_notice()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            """{"ticker":"KOYN","currency":"USD","listingNotice":{"status":"renamed","ticker":"KOYN","delistedOn":"2026-11-19","successorTicker":"FDGX"},"data":[{"date":"2026-11-19","open":10.38,"high":10.38,"low":10.37,"close":10.38,"adjustedClose":10.38,"volume":35036}],"meta":{"limit":500,"offset":0,"count":1,"hasMore":false}}"""
        );

        var history = await Client()
            .GetPriceHistory(
                "eq_key",
                "KOYN",
                new DateOnly(2026, 11, 9),
                new DateOnly(2026, 11, 30),
                CancellationToken.None
            );

        (
            history.ListingNotice.Status,
            history.ListingNotice.DelistedOn,
            history.ListingNotice.SuccessorTicker
        )
            .Should()
            .Be(("renamed", new DateOnly(2026, 11, 19), "FDGX"));
        history.Data.Single().Close.Should().Be(10.38m);
    }

    // Every page of a retired ticker's dividends must be the retired listing's own: a page without the notice voids
    // the whole read.
    [Fact]
    public async Task A_retired_tickers_dividends_are_null_when_a_page_is_not_its_own()
    {
        var rows = string.Join(
            ",",
            Enumerable
                .Range(0, 500)
                .Select(index =>
                    "{\"exDate\":\"2020-01-"
                    + (index % 28 + 1).ToString("00")
                    + "\",\"amountPerShare\":0.1,\"currency\":\"USD\"}"
                )
        );
        _handler.Answer(
            HttpStatusCode.OK,
            $$$"""{"listingNotice":{"status":"delisted","ticker":"XYZ"},"data":[{{{rows}}}],"meta":{"limit":500,"offset":0,"count":500,"hasMore":true}}"""
        );
        _handler.Answer(
            HttpStatusCode.OK,
            """{"data":[{"exDate":"2026-11-27","amountPerShare":5.0,"currency":"USD"}],"meta":{"limit":500,"offset":500,"count":1,"hasMore":false}}"""
        );

        var dividends = await Client().GetRetiredDividends("eq_key", "XYZ", CancellationToken.None);

        dividends.Should().BeNull();
        _handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_stock_profile_names_the_company_sector_and_industry()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            """{"ticker":"ETN","exchange":"XNYS","market":"US","companyName":"Eaton Corporation plc","sector":"Industrials","industry":"Specialty Industrial Machinery","cik":"0001551182","otherListings":[]}"""
        );

        var profile = await Client().GetStockProfile("eq_key", "ETN", CancellationToken.None);

        profile.Sector.Should().Be("Industrials");
        profile.Industry.Should().Be("Specialty Industrial Machinery");
        _handler
            .Requests.Single()
            .RequestUri!.ToString()
            .Should()
            .Be("https://api.example.test/v1/stocks/ETN");
    }

    [Fact]
    public async Task A_valuation_gives_the_market_value_and_the_close_it_was_taken_at()
    {
        _handler.Answer(
            HttpStatusCode.OK,
            """{"ticker":"NVDA","companyName":"Nvidia Corp","marketCap":3924685000000.0,"marketCapCloseDate":"2026-11-13","peRatio":20.59}"""
        );

        var valuation = await Client().GetValuation("eq_key", "NVDA", CancellationToken.None);

        valuation.MarketCap.Should().Be(3924685000000.0);
        valuation.MarketCapCloseDate.Should().Be(new DateOnly(2026, 11, 13));
        valuation.MarketCapWithheldReason.Should().BeNull();
        _handler
            .Requests.Single()
            .RequestUri!.ToString()
            .Should()
            .Be("https://api.example.test/v1/stocks/NVDA/valuation-multiples");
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
