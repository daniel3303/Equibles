using System.Collections.Concurrent;
using System.Net;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec;
using Equibles.UnitTests.Integrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Equibles.UnitTests.Sec;

public class SecEdgarClientBehindOthersTests
{
    [Fact]
    public async Task GetDocumentFileBytesBehindOthers_YieldsToEarlierAndLaterOrdinaryRequests()
    {
        var clock = new FakeTimeProvider();
        var window = TimeSpan.FromSeconds(1);
        var limiter = new RateLimiter(clock, maxRequests: 1, timeWindow: window);
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var client = new SecEdgarClient(
            limiter,
            http,
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder().Build()
        );
        Task<byte[]> Get(string filename) => client.GetDocumentFileBytes("1", "0-0-0", filename);

        await Get("initial");
        var earlier = new ManualTaskScheduler();
        var background = new ManualTaskScheduler();
        var later = new ManualTaskScheduler();
        var earlierRead = earlier.Start(() => Get("earlier"));
        var backgroundRead = background.Start(() =>
            client.GetDocumentFileBytesBehindOthers("1", "0-0-0", "behind")
        );
        var laterRead = later.Start(() => Get("later"));
        handler.Sent.Should().Equal("initial");

        // Run the background waiter first when each slot opens. An admitted caller's
        // continuation can reach the handler after a later admission.
        clock.Advance(window);
        background.RunReady();
        handler.Sent.Should().Equal("initial");
        earlier.RunReady();
        later.RunReady();
        handler.Sent.Should().Equal("initial", "earlier");

        clock.Advance(window);
        background.RunReady();
        handler.Sent.Should().Equal("initial", "earlier");
        later.RunReady();
        handler.Sent.Should().Equal("initial", "earlier", "later");

        clock.Advance(window);
        background.RunReady();
        handler.Sent.Should().Equal("initial", "earlier", "later", "behind");
        earlierRead.IsCompletedSuccessfully.Should().BeTrue();
        laterRead.IsCompletedSuccessfully.Should().BeTrue();
        backgroundRead.IsCompletedSuccessfully.Should().BeTrue();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Sent { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Sent.Enqueue(request.RequestUri.Segments[^1]);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) }
            );
        }
    }
}
