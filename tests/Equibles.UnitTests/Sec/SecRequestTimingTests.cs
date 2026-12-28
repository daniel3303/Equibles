using System.Net;
using System.Net.Http.Headers;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Equibles.UnitTests.Sec;

public class SecRequestTimingTests
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Held = TimeSpan.FromMilliseconds(100);

    private static readonly SecFullTextSearchQuery Query = new(
        "phrase",
        ["8-K"],
        new DateOnly(2026, 1, 2),
        new DateOnly(2026, 1, 5)
    );

    [Fact]
    public async Task LimiterWait_DocumentRequestHeldByTheLimiter_StatesTheWait()
    {
        var clock = new FakeTimeProvider();
        var transport = new Transport(() => Answer(HttpStatusCode.OK));
        var client = Client(clock, transport);

        await client.GetDocumentFileBytes("1", "0-0-0", "first");
        await SendHeld(clock, transport, () => client.GetDocumentFileBytes("1", "0-0-0", "second"));

        transport.Waits.Should().HaveCount(2);
        transport.Waits[0].Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
        transport.Waits[1].Should().BeGreaterThanOrEqualTo(Held);
    }

    [Fact]
    public async Task LimiterWait_SearchHeldByTheLimiter_StatesTheWaitAndStillThrowsTheRefusal()
    {
        var clock = new FakeTimeProvider();
        var transport = new Transport(() => Answer(HttpStatusCode.Forbidden));
        var client = Client(clock, transport);
        Func<Task> search = () => client.SearchFilings(Query, 0);

        await search.Should().ThrowAsync<SecSearchRefusedException>();
        await SendHeld(
            clock,
            transport,
            () => search.Should().ThrowAsync<SecSearchRefusedException>()
        );

        transport.Waits.Should().HaveCount(2, "a refused search is never repeated");
        transport.Waits[1].Should().BeGreaterThanOrEqualTo(Held);
    }

    [Fact]
    public async Task LimiterWait_RetryAfterServerError_LeavesTheBackoffOut()
    {
        var backoff = TimeSpan.FromSeconds(1);
        var transport = new Transport(
            () =>
            {
                var response = Answer(HttpStatusCode.ServiceUnavailable);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(backoff);
                return response;
            },
            () => Answer(HttpStatusCode.OK)
        );
        var client = Client(new FakeTimeProvider(), transport, maxRequests: 5);
        var started = TimeProvider.System.GetTimestamp();

        var bytes = await client.GetDocumentFileBytes("1", "0-0-0", "file");

        bytes.Should().Equal(1);
        transport.Waits.Should().HaveCount(2);
        // The whole call includes the backoff; the wait stated on the retry does not.
        var rest = TimeProvider.System.GetElapsedTime(started) - transport.Waits[1];
        rest.Should().BeGreaterThanOrEqualTo(backoff - TimeSpan.FromMilliseconds(50));
    }

    // The limiter runs on the fake clock, so the request is held until the clock moves.
    private static async Task SendHeld(FakeTimeProvider clock, Transport transport, Func<Task> send)
    {
        var sent = transport.Waits.Count;
        var request = send();
        await Task.Delay(Held + TimeSpan.FromMilliseconds(50));
        transport.Waits.Should().HaveCount(sent, "the limiter still holds the request");
        clock.Advance(Window);
        await request;
    }

    private static SecEdgarClient Client(
        TimeProvider clock,
        HttpMessageHandler transport,
        int maxRequests = 1
    ) =>
        new(
            new RateLimiter(clock, maxRequests, Window),
            new HttpClient(transport),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder().Build()
        );

    private static HttpResponseMessage Answer(HttpStatusCode status) =>
        new(status) { Content = new ByteArrayContent([1]) };

    private sealed class Transport(params Func<HttpResponseMessage>[] answers) : HttpMessageHandler
    {
        public List<TimeSpan> Waits { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            request.Method.Should().Be(HttpMethod.Get);
            request
                .Options.TryGetValue(SecRequestTiming.LimiterWait, out var wait)
                .Should()
                .BeTrue();
            var answer = answers[Math.Min(Waits.Count, answers.Length - 1)];
            Waits.Add(wait);
            return Task.FromResult(answer());
        }
    }
}
