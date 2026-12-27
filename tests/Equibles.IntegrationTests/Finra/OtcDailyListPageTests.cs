using System.Net;
using Equibles.Integrations.Finra;
using Equibles.Integrations.Finra.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.IntegrationTests.Finra;

public class OtcDailyListPageTests
{
    private const string Row = """
        {"OTCDailyListID":1,"dividendMasterID":0,"calendarDay":"2026-03-01",
        "dailyListDatetime":"2026-03-01 11:22:33.0","exDate":"2026-03-02 12:00:00.0",
        "dailyListEventCode":"X","dailyListReasonDescription":"Synthetic action",
        "oldSymbolCode":"TESTA","newSymbolCode":null,"oldMarketCategoryCode":"A",
        "newMarketCategoryCode":null,"oldClassText":"Synthetic","newClassText":null,
        "securityAddFlag":"N","securityDeleteFlag":"Y","changeSymbolFlag":"N",
        "forwardSplitRate":"0.123456789012345678901234567890123","reverseSplitRate":null,
        "oldADROrdinaryShareRate":null,"newADROrdnyShareRate":"2.00"}
        """;

    [Fact]
    public async Task GetOtcDailyListPage_RetainsMetadataAndExactPayload()
    {
        using var handler = new DailyListHandler($"[{Row}]");
        using var http = new HttpClient(handler);
        var page = await CreateClient(http).GetOtcDailyListPage(2, 10);

        page.Offset.Should().Be(2);
        page.Total.Should().Be(4);
        page.SchemaVersion.Should().Be("1");
        var row = page.Records.Should().ContainSingle().Which;
        row.OtcDailyListId.Should().Be("1");
        row.DividendMasterId.Should().Be("0");
        row.OldSymbol.Should().Be("TESTA");
        row.NewSymbol.Should().BeNull();
        row.DailyListDatetime.Should().Be("2026-03-01 11:22:33.0");
        row.PublishedAt.Should().BeNull();
        row.ExDate.Should().Be(new DateOnly(2026, 3, 2));
        row.ExDateText.Should().Be("2026-03-02 12:00:00.0");
        row.PayloadJson.Should().Contain("2026-03-02 12:00:00.0");
        row.ForwardRate.Should().Be("0.123456789012345678901234567890123");
        row.NewAdrRate.Should().Be("2.00");
        row.DeleteFlag.Should().Be("Y");
        handler.RequestBody.Should().Contain("\"offset\":2").And.Contain("\"OTCDailyListID\"");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[{}]")]
    [InlineData("[")]
    [InlineData("""[{"OTCDailyListID":1,"OTCDailyListID":2}]""")]
    public async Task GetOtcDailyListPage_InvalidPayload_IsRejected(string body)
    {
        using var handler = new DailyListHandler(body);
        using var http = new HttpClient(handler);

        await ((Func<Task>)(() => CreateClient(http).GetOtcDailyListPage(2, 10)))
            .Should()
            .ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("OTCDailyListID", "otcDailyListId")]
    [InlineData("oldSymbolCode", "oldSymbol")]
    [InlineData("2026-03-01 11:22:33.0", "2026-03-01T11:22:33Z")]
    [InlineData("2026-03-02 12:00:00.0", "2026-02-30 12:00:00.0")]
    [InlineData("2026-03-01", "2026-02-30")]
    public async Task GetOtcDailyListPage_BadSourceField_IsRejected(
        string field,
        string replacement
    )
    {
        using var handler = new DailyListHandler($"[{Row.Replace(field, replacement)}]");
        using var http = new HttpClient(handler);

        await ((Func<Task>)(() => CreateClient(http).GetOtcDailyListPage(2, 10)))
            .Should()
            .ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData(null, "4", "1")]
    [InlineData("2", "-1", "1")]
    [InlineData("2", "4", null)]
    [InlineData("2", "4", "2")]
    public async Task GetOtcDailyListPage_MissingOrInvalidHeader_IsRejected(
        string offset,
        string total,
        string version
    )
    {
        using var handler = new DailyListHandler($"[{Row}]", offset, total, version);
        using var http = new HttpClient(handler);
        await ((Func<Task>)(() => CreateClient(http).GetOtcDailyListPage(2, 10)))
            .Should()
            .ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task GetOtcDailyListPage_PreCancelled_DoesNotSend()
    {
        using var handler = new DailyListHandler("[]");
        using var http = new HttpClient(handler);

        await (
            (Func<Task>)(
                () => CreateClient(http).GetOtcDailyListPage(0, 10, new CancellationToken(true))
            )
        )
            .Should()
            .ThrowAsync<OperationCanceledException>();
        handler.RequestBody.Should().BeNull();
    }

    private static FinraClient CreateClient(HttpClient http) =>
        new(http, NullLogger<FinraClient>.Instance, Options.Create(new FinraOptions()));

    private sealed class DailyListHandler(
        string body,
        string offset = "2",
        string total = "4",
        string version = "1"
    ) : HttpMessageHandler
    {
        public string RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (
                request.RequestUri!.AbsolutePath.EndsWith("/access_token", StringComparison.Ordinal)
            )
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"access_token":"synthetic","expires_in":3600}"""
                    ),
                };
            }

            request.RequestUri.AbsolutePath.Should().Be("/data/group/otcMarket/name/otcDailyList");
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            };
            if (offset != null)
                response.Headers.Add("record-offset", offset);
            if (total != null)
                response.Headers.Add("record-total", total);
            if (version != null)
                response.Headers.Add("data-version", version);
            return response;
        }
    }
}
