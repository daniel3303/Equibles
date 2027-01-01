using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Every read of the ticker directory reaches the capture sink, whichever entry point made it and
/// however it ended: a read left out would later look like a day nobody tried.
/// </summary>
public class SecEdgarClientTickerDirectoryCaptureTests
{
    private const string Directory = """
        {"fields":["cik","name","ticker","exchange"],
         "data":[[42,"Alfa Inc.","ALFA","Nasdaq"],[43,"Beta Corp","BETA",null],[44,"No ticker","",null]]}
        """;

    private readonly RecordingSink _sink = new();

    [Fact]
    public async Task GetActiveCompanies_OffersTheFileAsSent()
    {
        var before = DateTime.UtcNow;
        await Client(() => Ok(Directory)).GetActiveCompanies();

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Url.AbsolutePath.Should().EndWith("/company_tickers_exchange.json");
        capture.RequestedAt.Should().BeOnOrAfter(before);
        capture.CompletedAt.Should().BeOnOrAfter(capture.RequestedAt);
        capture
            .Sha256.Should()
            .Be(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Directory))));
        capture.LastModified.Should().Be("Fri, 18 Dec 2026 21:00:00 GMT");
        capture.ETag.Should().Be("W/\"1a2b\"");
        capture.Failure.Should().BeNull();
        capture.RowsRead.Should().Be(3);
        capture.RowsUnusable.Should().Be(1);
        capture.RequestsSent.Should().Be(1);
        capture.LastRequestSentAt.Should().BeOnOrAfter(capture.RequestedAt);
        capture.Abandoned.Should().BeFalse();
        capture
            .Rows.Should()
            .Equal(
                new SecTickerDirectoryRow("42", "Alfa Inc.", "ALFA", "Nasdaq"),
                new SecTickerDirectoryRow("43", "Beta Corp", "BETA", null)
            );
    }

    [Fact]
    public async Task GetUnlistedTickerRegistrants_OffersItsReadToo()
    {
        await Client(() => Ok(Directory)).GetUnlistedTickerRegistrants();

        _sink.Captures.Should().ContainSingle().Which.Rows.Should().HaveCount(2);
    }

    [Fact]
    public async Task FailureAfterRetries_OffersOneCaptureWithTheCallersException()
    {
        var calls = 0;
        var client = Client(() =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });

        var thrown = await Record.ExceptionAsync(client.GetUnlistedTickerRegistrants);

        calls.Should().BeGreaterThan(1);
        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.RequestsSent.Should().Be(calls);
        capture.Abandoned.Should().BeFalse();
        capture.Failure.Should().BeSameAs(thrown).And.BeOfType<HttpRequestException>();
        capture.Sha256.Should().BeNull();
        capture.Rows.Should().BeNull();
        capture.CompletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task UnparseableBody_OffersItsHashAndTheFailure()
    {
        var thrown = await Record.ExceptionAsync(
            Client(() => Ok("<html>blocked")).GetUnlistedTickerRegistrants
        );

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Failure.Should().NotBeNull().And.BeSameAs(thrown);
        capture.Sha256.Should().NotBeNull();
        capture.Rows.Should().BeNull();
    }

    [Fact]
    public async Task ChangedColumns_OfferNoRows()
    {
        await Record.ExceptionAsync(
            Client(() =>
                Ok("""{"fields":["cik","name","symbol"],"data":[[1,"A","B"]]}""")
            ).GetActiveCompanies
        );

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Rows.Should().BeNull();
        capture.Failure.Should().BeNull();
        capture.RowsRead.Should().Be(1);
    }

    [Theory]
    [InlineData("""{"fields":["cik","name","ticker","exchange"],"rows":[[1,"A","B","NYSE"]]}""", 0)]
    [InlineData(
        """{"fields":["cik","name","ticker","exchange"],"data":[[1,"A"," ","NYSE"],[null,"B","C",""]]}""",
        2
    )]
    public async Task FileWithNoUsableRow_OffersNoRowsAndCountsThem(string body, int rows)
    {
        await Client(() => Ok(body)).GetActiveCompanies();

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Rows.Should().BeNull();
        (capture.RowsRead, capture.RowsUnusable).Should().Be((rows, rows));
    }

    [Fact]
    public async Task EmptyDirectory_OffersAnEmptyListOfRows()
    {
        await Client(() => Ok("""{"fields":["cik","name","ticker","exchange"],"data":[]}"""))
            .GetActiveCompanies();

        _sink.Captures.Should().ContainSingle().Which.Rows.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task HostShutdown_OffersAnAbandonedRead()
    {
        using var stopping = new CancellationTokenSource();
        var client = Client(
            () =>
            {
                stopping.Cancel();
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            },
            stopping.Token
        );

        var thrown = await Record.ExceptionAsync(client.GetUnlistedTickerRegistrants);

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Abandoned.Should().BeTrue();
        capture.Failure.Should().BeSameAs(thrown).And.BeAssignableTo<OperationCanceledException>();
        capture.RequestsSent.Should().Be(1);
    }

    [Fact]
    public async Task UnparseableBodyWhileTheHostStops_IsStillTheSourcesFailure()
    {
        // The stop arrives once the whole answer is in hand, which is when the client says so.
        using var stopping = new CancellationTokenSource();
        var notifier = Substitute.For<ISecRateLimitNotifier>();
        notifier
            .Reachable(Arg.Any<string>())
            .Returns(Task.CompletedTask)
            .AndDoes(_ => stopping.Cancel());
        var client = Client(() => Ok("<html>blocked"), stopping.Token, notifier);

        await Record.ExceptionAsync(client.GetUnlistedTickerRegistrants);

        stopping.IsCancellationRequested.Should().BeTrue();
        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Abandoned.Should().BeFalse();
        capture.Failure.Should().NotBeNull();
        capture.Sha256.Should().NotBeNull();
    }

    // The first answer takes a second and fails, the two-second backoff follows, and the second answer
    // takes three.
    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Read_StampsEveryTimeFromTheClientsClock(HttpStatusCode lastAnswer)
    {
        var start = new DateTimeOffset(2026, 1, 14, 17, 0, 0, TimeSpan.Zero);
        var clock = new BackoffClock(start);
        var calls = 0;
        var client = Client(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(++calls == 1 ? 1 : 3));
            if (calls == 1)
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            return lastAnswer == HttpStatusCode.OK
                ? Ok(Directory)
                : new HttpResponseMessage(lastAnswer);
        });
        // The constructor that takes a clock takes no sink.
        typeof(SecEdgarClient)
            .GetField("_clock", BindingFlags.NonPublic | BindingFlags.Instance)
            .SetValue(client, clock);

        var thrown = await Record.ExceptionAsync(client.GetActiveCompanies);

        var capture = _sink.Captures.Should().ContainSingle().Subject;
        capture.Failure.Should().BeSameAs(thrown);
        (capture.Failure == null).Should().Be(lastAnswer == HttpStatusCode.OK);
        capture.RequestedAt.Should().Be(start.UtcDateTime);
        capture.LastRequestSentAt.Should().Be(start.UtcDateTime.AddSeconds(3));
        capture.CompletedAt.Should().Be(start.UtcDateTime.AddSeconds(6));
    }

    private SecEdgarClient Client(
        Func<HttpResponseMessage> respond,
        CancellationToken stopping = default,
        ISecRateLimitNotifier notifier = null
    ) =>
        new(
            new HttpClient(new Handler(respond)),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["Sec:ContactEmail"] = "test@example.com",
                        ["Sec:RateLimitPauseSeconds"] = "0",
                    }
                )
                .Build(),
            rateLimitNotifier: notifier,
            hostLifetime: Host(stopping),
            tickerDirectorySink: _sink
        );

    private static IHostApplicationLifetime Host(CancellationToken stopping)
    {
        var host = Substitute.For<IHostApplicationLifetime>();
        host.ApplicationStopping.Returns(stopping);
        return host;
    }

    private static HttpResponseMessage Ok(string body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body),
        };
        response.Headers.TryAddWithoutValidation("ETag", "W/\"1a2b\"");
        response.Content.Headers.TryAddWithoutValidation(
            "Last-Modified",
            "Fri, 18 Dec 2026 21:00:00 GMT"
        );
        return response;
    }

    private sealed class RecordingSink : ISecTickerDirectoryCaptureSink
    {
        public List<SecTickerDirectoryCapture> Captures { get; } = [];

        public Task Captured(SecTickerDirectoryCapture capture)
        {
            Captures.Add(capture);
            return Task.CompletedTask;
        }
    }

    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(respond());
    }
}
