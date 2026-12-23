using System.Collections.Concurrent;
using System.Net;
using Equibles.Integrations.Sec;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

public class SecEdgarClientBehindOthersTests
{
    // The limiter sends five a second and queues the rest at once, so the request made behind the
    // others is in the middle of a queue that takes three seconds, and must still be sent last.
    [Fact]
    public async Task GetDocumentFileBytesBehindOthers_WhileOthersWait_IsSentAfterAllOfThem()
    {
        var handler = new RecordingHandler();
        var client = new SecEdgarClient(
            new HttpClient(handler),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder().Build()
        );
        Task<byte[]> Other(int index) => client.GetDocumentFileBytes("1", "0-0-0", $"other{index}");

        var requests = Enumerable.Range(0, 8).Select(Other).ToList();
        requests.Add(client.GetDocumentFileBytesBehindOthers("1", "0-0-0", "behind"));
        requests.AddRange(Enumerable.Range(8, 7).Select(Other));
        await Task.WhenAll(requests);

        handler.Sent.Should().HaveCount(16);
        handler.Sent.Last().Should().Be("behind");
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
