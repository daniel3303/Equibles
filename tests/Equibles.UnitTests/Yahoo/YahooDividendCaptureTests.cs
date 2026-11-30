using System.Net;
using Equibles.Integrations.Yahoo;
using Equibles.Integrations.Yahoo.Models;
using Equibles.Yahoo.HostedService.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Yahoo;

public class YahooDividendCaptureTests
{
    [Fact]
    public async Task Map_PenceQuotedLondonChart_StoresTheDividendInPounds()
    {
        var cassette = await File.ReadAllTextAsync(
            Path.Combine("TestAssets", "Yahoo", "PenceDividends", "bp-l.json")
        );
        var client = new SessionStubbedYahooClient(new HttpClient(new CassetteHandler(cassette)));
        var chart = await client.GetChart(
            "BP.L",
            new DateOnly(2026, 10, 30),
            new DateOnly(2026, 11, 30)
        );

        var dividend = YahooDividendCapture.Map(chart).Should().ContainSingle().Subject;

        dividend.ExDate.Should().Be(new DateOnly(2026, 11, 12));
        dividend.Currency.Should().Be("GBP");
        dividend.AmountPerShare.Should().Be(0.066190977m);
    }

    [Fact]
    public void Map_MajorUnitChart_KeepsTheAmountAndCurrency()
    {
        var chart = new YahooChartData
        {
            SourceIdentity = new YahooChartSourceIdentity { Currency = "EUR" },
            Dividends =
            [
                new CashDividendEvent { Date = new DateOnly(2026, 5, 20), Amount = 0.25m },
            ],
        };

        var dividend = YahooDividendCapture.Map(chart).Should().ContainSingle().Subject;

        dividend.Currency.Should().Be("EUR");
        dividend.AmountPerShare.Should().Be(0.25m);
    }

    private sealed class SessionStubbedYahooClient(HttpClient httpClient)
        : YahooFinanceClient(httpClient, NullLogger<YahooFinanceClient>.Instance)
    {
        protected override Task<(string Crumb, string CookieHeader)> EnsureSession() =>
            Task.FromResult<(string Crumb, string CookieHeader)>(("test-crumb", "A=1"));
    }

    private sealed class CassetteHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
            );
    }
}
