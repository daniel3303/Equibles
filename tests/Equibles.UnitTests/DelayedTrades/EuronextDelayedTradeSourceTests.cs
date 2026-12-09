using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: the source composes the venue's file URL from the file, location and window, treats a 404 as
/// "no session" rather than a fault, retries a throttle or server error, refuses a redirect off the
/// official origin, and records the zip's hash and size on the served file. Where the location's product
/// list is read, the funds file comes beside a served equities file as its companion, and one that fails
/// within its time budget comes back unread instead of failing the fetch.
/// </summary>
public class EuronextDelayedTradeSourceTests
{
    private static readonly byte[] Zip = TradesFixture.Zip(
        TradesFixture.Csv(TradesFixture.HeaderOnly)
    );

    private static (EuronextDelayedTradeSource Source, DelayedTradeTestHandler Handler) Build(
        params (HttpStatusCode, byte[], Uri)[] responses
    )
    {
        var handler = new DelayedTradeTestHandler(responses);
        return (new EuronextDelayedTradeSource(new HttpClient(handler)), handler);
    }

    [Theory]
    [InlineData(DelayedTradeWindow.CurrentSession, "CURRENT_TRADING_DAY")]
    [InlineData(DelayedTradeWindow.PreviousSession, "PREVIOUS_TRADING_DAY")]
    public void FileUrl_NamesTheWindowAndLocation(DelayedTradeWindow window, string segment)
    {
        EuronextDelayedTradeSource
            .FileUrl("LIS", window)
            .ToString()
            .Should()
            .Be(
                $"https://marketdata.euronext.com/data-reporting-service/trades-file/download/EQUITIES/{segment}/LIS"
            );
    }

    [Fact]
    public void FileUrl_NamesTheFundsFile()
    {
        EuronextDelayedTradeSource
            .FileUrl("AMS", DelayedTradeWindow.CurrentSession, EuronextTradesFileKind.Funds)
            .ToString()
            .Should()
            .Be(
                "https://marketdata.euronext.com/data-reporting-service/trades-file/download/ETFS_FUNDS/CURRENT_TRADING_DAY/AMS"
            );
    }

    [Fact]
    public async Task AFetchWhereTheProductListIsRead_BringsTheFundsFileBesideTheEquitiesFile()
    {
        var funds = TradesFixture.Zip(
            TradesFixture.Csv(TradesFixture.AmsterdamFundsExcerpt),
            EuronextTradesFileParser.FundsEntryName
        );
        var (source, handler) = Build(
            (HttpStatusCode.OK, Zip, null),
            (HttpStatusCode.OK, funds, null)
        );

        var file = await source.Fetch(
            "AMS",
            DelayedTradeWindow.PreviousSession,
            CancellationToken.None
        );

        handler
            .Requests.Select(uri => uri.ToString())
            .Should()
            .Equal(
                "https://marketdata.euronext.com/data-reporting-service/trades-file/download/EQUITIES/PREVIOUS_TRADING_DAY/AMS",
                "https://marketdata.euronext.com/data-reporting-service/trades-file/download/ETFS_FUNDS/PREVIOUS_TRADING_DAY/AMS"
            );
        file.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(Zip)));
        var companion = file.Companions.Should().ContainSingle().Subject;
        companion.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        companion.SourceUrl.Should().Be(handler.Requests[1].ToString());
        companion.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(funds)));
        companion.TermsUrl.Should().Be(EuronextDelayedTradeTerms.TermsUrl);
        file.SessionSha256.Should().NotBe(file.Sha256).And.NotBe(companion.Sha256);
        file.SessionBytes.Should().Be(Zip.Length + funds.Length);
        source
            .Parse(file, new DelayedTradeParseCounters())
            .Should()
            .BeEmpty("the equities file is header only");
        source.Parse(companion, new DelayedTradeParseCounters()).Should().HaveCount(56);
    }

    [Fact]
    public async Task AFundsFileNotServed_IsAWindowInWhichNoFundTraded()
    {
        var (source, _) = Build(
            (HttpStatusCode.OK, Zip, null),
            (HttpStatusCode.NotFound, [], null)
        );

        var file = await source.Fetch(
            "PAR",
            DelayedTradeWindow.CurrentSession,
            CancellationToken.None
        );

        file.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        file.Companions.Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(DelayedTradeFetchOutcome.NoSession);
    }

    [Fact]
    public async Task NoEquitiesFile_AsksForNoFundsFile()
    {
        var (source, handler) = Build((HttpStatusCode.NotFound, [], null));

        var file = await source.Fetch(
            "AMS",
            DelayedTradeWindow.CurrentSession,
            CancellationToken.None
        );

        file.Outcome.Should().Be(DelayedTradeFetchOutcome.NoSession);
        file.Companions.Should().BeEmpty();
        handler.Requests.Should().ContainSingle();
    }

    // A refused, failing or hung funds file must never cost the session its shares: it comes back unread beside the
    // served equities file, and the import reads the session without it.
    [Fact]
    public async Task AFundsFileThatIsRefused_IsCarriedUnreadBesideTheEquitiesFile()
    {
        var (source, handler) = Build(
            (HttpStatusCode.OK, Zip, null),
            (HttpStatusCode.Forbidden, [], null)
        );

        var file = await source.Fetch(
            "OSL",
            DelayedTradeWindow.PreviousSession,
            CancellationToken.None
        );

        file.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        file.Content.Should().Equal(Zip);
        var funds = file.Companions.Should().ContainSingle().Subject;
        funds.Outcome.Should().Be(DelayedTradeFetchOutcome.Unreadable);
        funds.Failure.Should().BeOfType<HttpRequestException>();
        funds.SourceUrl.Should().Be(handler.Requests[1].ToString());
        funds.Content.Should().BeNull();
        source.Parse(funds, new DelayedTradeParseCounters()).Should().BeEmpty();
    }

    [Fact]
    public async Task AFundsFileAnsweringOffTheOrigin_IsCarriedUnread()
    {
        var (source, _) = Build(
            (HttpStatusCode.OK, Zip, null),
            (HttpStatusCode.OK, Zip, new Uri("https://cdn.example.com/funds.zip"))
        );

        var file = await source.Fetch(
            "PAR",
            DelayedTradeWindow.CurrentSession,
            CancellationToken.None
        );

        file.Companions.Single().Failure.Should().BeOfType<InvalidDataException>();
    }

    [Fact]
    public async Task AFundsFileThatKeepsFailing_CostsNoMoreThanItsBudget()
    {
        var (_, handler) = Build(
            (HttpStatusCode.OK, Zip, null),
            (HttpStatusCode.InternalServerError, [], null)
        );
        var source = new EuronextDelayedTradeSource(new HttpClient(handler))
        {
            CompanionFetchBudget = TimeSpan.FromMilliseconds(500),
        };
        var watch = Stopwatch.StartNew();

        var file = await source.Fetch(
            "AMS",
            DelayedTradeWindow.CurrentSession,
            CancellationToken.None
        );

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        file.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        var funds = file.Companions.Single();
        funds.Outcome.Should().Be(DelayedTradeFetchOutcome.Unreadable);
        funds.Failure.Should().BeOfType<TimeoutException>();
        handler.Requests.Should().HaveCount(2, "the retry wait outlasts the budget");
    }

    [Fact]
    public async Task AFundsFileThatHangs_CostsNoMoreThanItsBudget()
    {
        var source = new EuronextDelayedTradeSource(new HttpClient(new HangingFundsHandler(Zip)))
        {
            CompanionFetchBudget = TimeSpan.FromMilliseconds(300),
        };
        var watch = Stopwatch.StartNew();

        var file = await source.Fetch(
            "PAR",
            DelayedTradeWindow.CurrentSession,
            CancellationToken.None
        );

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        file.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        file.Companions.Single().Failure.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public async Task AFetchCancelledWhileTheFundsFileHangs_IsCancelled_NotUnread()
    {
        var source = new EuronextDelayedTradeSource(new HttpClient(new HangingFundsHandler(Zip)));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var act = () => source.Fetch("PAR", DelayedTradeWindow.CurrentSession, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // Serves the equities file and never answers the funds file until the request is cancelled.
    private sealed class HangingFundsHandler(byte[] equities) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (request.RequestUri.AbsolutePath.Contains("/ETFS_FUNDS/"))
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(equities),
                RequestMessage = request,
            };
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("lis")]
    [InlineData("LIS/../PAR")]
    public void FileUrl_RefusesAnythingButAShortUpperCaseLocation(string location)
    {
        var act = () =>
            EuronextDelayedTradeSource.FileUrl(location, DelayedTradeWindow.CurrentSession);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task AServedZip_CarriesItsHashSizeAndTerms()
    {
        var (source, handler) = Build((HttpStatusCode.OK, Zip, null));

        var file = await source.Fetch(
            "LIS",
            DelayedTradeWindow.PreviousSession,
            CancellationToken.None
        );

        file.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        file.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(Zip)));
        file.Bytes.Should().Be(Zip.Length);
        file.Content.Should().Equal(Zip);
        file.TermsUrl.Should().Be(EuronextDelayedTradeTerms.TermsUrl);
        file.SourceUrl.Should().Be(handler.Requests.Single().ToString());
        file.FetchedAtUtc.Kind.Should().Be(DateTimeKind.Utc);
        source.Parse(file, new DelayedTradeParseCounters()).Should().BeEmpty();
    }

    [Fact]
    public async Task ANotFound_IsNoSession_NotAFault()
    {
        var (source, _) = Build((HttpStatusCode.NotFound, [], null));

        var file = await source.Fetch(
            "LIS",
            DelayedTradeWindow.CurrentSession,
            CancellationToken.None
        );

        file.Outcome.Should().Be(DelayedTradeFetchOutcome.NoSession);
        file.Content.Should().BeNull();
        file.Sha256.Should().BeNull();
        source.Parse(file, new DelayedTradeParseCounters()).Should().BeEmpty();
    }

    [Fact]
    public async Task AServerError_IsRetriedThenServed()
    {
        var (source, handler) = Build(
            (HttpStatusCode.ServiceUnavailable, [], null),
            (HttpStatusCode.OK, Zip, null)
        );

        var file = await source.Fetch(
            "LIS",
            DelayedTradeWindow.PreviousSession,
            CancellationToken.None
        );

        file.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task ARedirectOffTheOrigin_IsRefused()
    {
        var (source, _) = Build(
            (HttpStatusCode.OK, Zip, new Uri("https://cdn.example.com/trades.zip"))
        );

        var act = () =>
            source.Fetch("LIS", DelayedTradeWindow.PreviousSession, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*origin*");
    }

    [Fact]
    public async Task AClientError_Throws()
    {
        var (source, _) = Build((HttpStatusCode.Forbidden, [], null));

        var act = () =>
            source.Fetch("LIS", DelayedTradeWindow.PreviousSession, CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public void Attribution_NamesTheVenueAndItsTerms()
    {
        var source = new EuronextDelayedTradeSource(new HttpClient());
        source.SourceKey.Should().Be("euronext");
        source.Attribution.SourceName.Should().Be("Euronext");
        source
            .Attribution.TermsUrl.Should()
            .Be("https://www.euronext.com/delayed-data-terms-conditions");
    }
}
