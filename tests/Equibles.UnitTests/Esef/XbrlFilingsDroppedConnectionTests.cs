using System.Net;
using Equibles.Integrations.Common.Http;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Common.Retry;
using Equibles.Integrations.XbrlFilings;
using FluentAssertions;

namespace Equibles.UnitTests.Esef;

// A request the host never answered in full is sent again, a bounded number of times and never sooner than a
// growing wait; an answer the host gave, and the caller's own cancellation, are final.
public class XbrlFilingsDroppedConnectionTests
{
    private static readonly Uri Report = new("https://filings.xbrl.org/a/reports/a.xhtml");

    [Fact]
    public async Task GetFilings_HandshakeCutOff_AsksForTheSamePageAgain()
    {
        var host = new Host((n, _) => n == 0 ? throw HandshakeCutOff() : Task.FromResult(Page()));

        var page = await Client(host).GetFilings(7, 100);

        page.Filings.Should().HaveCount(3);
        host.Requests.Should().Equal(IndexUrl(7), IndexUrl(7));
        host.Time.Waits.Should().Equal(RetryBackoff.Exponential(0));
    }

    [Fact]
    public async Task GetFilings_BodyCutOff_ReadsTheWholePageAgain()
    {
        var host = new Host(
            (n, _) =>
                Task.FromResult(
                    n == 0
                        ? new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StreamContent(new CutOffStream()),
                        }
                        : Page()
                )
        );

        var page = await Client(host).GetFilings(7, 100);

        page.Filings.Should().HaveCount(3);
        host.Requests.Should().Equal(IndexUrl(7), IndexUrl(7));
    }

    // HttpClient's timeout ends with the headers, so nothing else ends a read the host leaves open without sending.
    [Fact]
    public async Task GetFilings_BodyGoesSilent_ReadsTheWholePageAgain()
    {
        var host = new Host(
            (n, _) =>
                Task.FromResult(
                    n == 0
                        ? new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StreamContent(new SilentStream()),
                        }
                        : Page()
                )
        );

        var page = await Client(host, TimeSpan.FromMilliseconds(200))
            .GetFilings(7, 100)
            .WaitAsync(TimeSpan.FromSeconds(30));

        page.Filings.Should().HaveCount(3);
        host.Requests.Should().Equal(IndexUrl(7), IndexUrl(7));
    }

    // The timeout is HttpClient's own, so the exception is the one it raises rather than one written here.
    [Fact]
    public async Task GetFilings_HttpClientTimeout_AsksForTheSamePageAgain()
    {
        var host = new Host(
            async (n, stop) =>
            {
                if (n == 0)
                    await Task.Delay(Timeout.InfiniteTimeSpan, stop);
                return Page();
            }
        );

        var page = await Client(host, TimeSpan.FromMilliseconds(200)).GetFilings(7, 100);

        page.Filings.Should().HaveCount(3);
        host.Requests.Should().HaveCountGreaterThan(1).And.OnlyContain(uri => uri == IndexUrl(7));
    }

    [Fact]
    public async Task GetFilings_EveryConnectionDropped_StopsAfterGrowingWaitsEachTakingItsTurn()
    {
        var host = new Host((_, _) => throw HandshakeCutOff());

        var dropped = await Record.ExceptionAsync(() => Client(host).GetFilings(7, 100));

        dropped
            .Should()
            .BeOfType<HttpRequestException>()
            .Which.InnerException.Should()
            .BeOfType<IOException>();
        host.Requests.Should().HaveCount(1 + XbrlFilingsClient.MaxDropRetries);
        host.Turns.Should().Be(host.Requests.Count, "a retry waits its turn like any request");
        host.Time.Waits.Should()
            .Equal(
                Enumerable
                    .Range(0, XbrlFilingsClient.MaxDropRetries)
                    .Select(RetryBackoff.Exponential)
            );
    }

    // One report or lookup holds its lane no longer for a dropped connection than for a refusal.
    [Fact]
    public async Task GetReport_EveryConnectionDropped_GivesUpWithinAnItemsPatience()
    {
        var host = new Host((_, _) => throw HandshakeCutOff());
        var start = host.Time.GetUtcNow();

        await FluentActions
            .Awaiting(() => Client(host).GetReport(Report))
            .Should()
            .ThrowAsync<HttpRequestException>();

        host.Requests.Should().HaveCountGreaterThan(1);
        (host.Time.GetUtcNow() - start)
            .Should()
            .BeLessThanOrEqualTo(XbrlFilingsClient.ItemThrottlePatience);
    }

    // A long download or a timeout has already spent the item's patience, so the bytes are not asked for again
    // at once; the caller comes back to the item on a later cycle.
    [Fact]
    public async Task GetReport_DroppedAfterItsPatience_IsNotSentAgain()
    {
        var time = new SkippedTime();
        var host = new Host(
            (_, _) =>
            {
                time.Advance(XbrlFilingsClient.ItemThrottlePatience);
                throw HandshakeCutOff();
            }
        )
        {
            Time = time,
        };

        await FluentActions
            .Awaiting(() => Client(host).GetReport(Report))
            .Should()
            .ThrowAsync<HttpRequestException>();

        host.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task GetFilings_StatusTheHostAnswered_IsNotAskedAgain()
    {
        var host = new Host(
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
        );

        await FluentActions
            .Awaiting(() => Client(host).GetFilings(7, 100))
            .Should()
            .ThrowAsync<HttpRequestException>();

        host.Requests.Should().ContainSingle();
    }

    // The size refusal is an IOException too, as a body cut off is, yet asking again would only download the
    // oversized report again.
    [Fact]
    public async Task GetReport_BodyPastTheCeiling_IsNotAskedAgain()
    {
        var host = new Host((_, _) => Task.FromResult(Page()));

        await FluentActions
            .Awaiting(() => Client(host).GetReport(Report, maxBytes: 10))
            .Should()
            .ThrowAsync<SameOriginSizeException>();

        host.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetFilings_CancelledByTheCaller_StopsWithoutAskingAgain(bool connectionDrops)
    {
        using var stop = new CancellationTokenSource();
        var host = new Host(
            async (_, sending) =>
            {
                await stop.CancelAsync();
                if (connectionDrops)
                    throw HandshakeCutOff();
                await Task.Delay(Timeout.InfiniteTimeSpan, sending);
                return Page();
            }
        );

        await FluentActions
            .Awaiting(() => Client(host).GetFilings(7, 100, stop.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        host.Requests.Should().ContainSingle();
    }

    private static XbrlFilingsClient Client(Host host, TimeSpan? timeout = null) =>
        new(new HttpClient(host) { Timeout = timeout ?? Timeout.InfiniteTimeSpan })
        {
            Pace = host,
            Gate = new ThrottleGate(
                host.Time,
                XbrlFilingsClient.RefusalPause,
                TimeSpan.FromMinutes(XbrlFilingsClient.MaxThrottlePauseMinutes)
            ),
        };

    private static Uri IndexUrl(int page) => XbrlFilingsClient.IndexUrl(page, 100);

    private static HttpRequestException HandshakeCutOff() =>
        new(
            "The SSL connection could not be established, see inner exception.",
            new IOException("Received an unexpected EOF or 0 bytes from the transport stream.")
        );

    private static HttpResponseMessage Page() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                File.ReadAllText(
                    Path.Combine(
                        AppContext.BaseDirectory,
                        "TestAssets",
                        "Esef",
                        "filings-fr-page.json"
                    )
                )
            ),
        };

    // Answers each request in turn from a script, and counts the turns the client took to send them.
    private sealed class Host(Func<int, CancellationToken, Task<HttpResponseMessage>> answer)
        : HttpMessageHandler,
            IRateLimiter
    {
        public SkippedTime Time { get; init; } = new();

        public List<Uri> Requests { get; } = [];

        public int Turns { get; private set; }

        public bool IsThrottled => false;

        public Task WaitAsync(CancellationToken cancellationToken = default)
        {
            Turns++;
            return Task.CompletedTask;
        }

        public void PauseFor(TimeSpan duration) => throw new NotSupportedException();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests.Add(request.RequestUri);
            var response = await answer(Requests.Count - 1, cancellationToken);
            response.RequestMessage = request;
            return response;
        }
    }

    // The start of a page, then a connection that stays open and sends nothing more.
    private sealed class SilentStream() : MemoryStream("{\"data\":["u8.ToArray())
    {
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return read;
        }
    }

    // The start of a page, then what a chunked body raises when its connection closes before the last chunk.
    private sealed class CutOffStream() : MemoryStream("{\"data\":["u8.ToArray())
    {
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            return read > 0
                ? read
                : throw new HttpIOException(
                    HttpRequestError.ResponseEnded,
                    "The response ended prematurely."
                );
        }
    }
}
