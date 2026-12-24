using System.Net;
using Equibles.Integrations.Finra;
using Equibles.Integrations.Finra.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.IntegrationTests.Finra;

public class OtcDailyListPageTests
{
    [Fact]
    public async Task GetOtcDailyListPage_RetainsMetadataAndExactPayload()
    {
        using var handler = new DailyListHandler(
            """
            [{"otcDailyListId":1,"calendarDay":"2026-03-01","oldSymbol":"TESTA","forwardRate":0.123456789012345678901234567890123}]
            """
        );
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        var page = await client.GetOtcDailyListPage(2, 10);

        page.Offset.Should().Be(2);
        page.Total.Should().Be(4);
        page.SchemaVersion.Should().Be("1");
        page.Records.Should().ContainSingle();
        page.Records[0].OtcDailyListId.Should().Be("1");
        page.Records[0].ForwardRate.Should().Be("0.123456789012345678901234567890123");
        page.Records[0].PayloadJson.Should().Contain("0.123456789012345678901234567890123");
        handler.RequestBody.Should().Contain("\"offset\":2").And.Contain("\"limit\":10");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[{}]")]
    [InlineData(
        """[{"otcDailyListId":1,"otcDailyListId":2,"calendarDay":"2026-03-01","oldSymbol":"TESTA"}]"""
    )]
    public async Task GetOtcDailyListPage_InvalidPayload_IsRejected(string body)
    {
        using var handler = new DailyListHandler(body);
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

    private sealed class DailyListHandler(string body) : HttpMessageHandler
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
            response.Headers.Add("record-offset", "2");
            response.Headers.Add("record-total", "4");
            response.Headers.Add("data-version", "1");
            return response;
        }
    }
}
