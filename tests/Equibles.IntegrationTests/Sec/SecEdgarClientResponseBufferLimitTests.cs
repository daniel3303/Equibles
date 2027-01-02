using System.Net;
using Equibles.Integrations.Sec;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins the SEC response buffer ceiling: oversized Content-Length and chunked bodies
/// fail once as <see cref="SecResponseTooLargeException"/>, bodies at the limit still
/// round-trip, a 404 artifact still returns empty, a stalled body still hits
/// <see cref="HttpClient.Timeout"/>, and a mid-body reset still retries.
/// </summary>
public class SecEdgarClientResponseBufferLimitTests
{
    private const int LimitMegabytes = 1;
    private const int LimitBytes = LimitMegabytes * 1024 * 1024;

    [Fact]
    public async Task GetDocumentFileBytes_OversizedContentLength_ThrowsWithoutReadingBodyOrRetrying()
    {
        var content = new UnreadOversizedContent(LimitBytes + 1);
        var handler = new FixedContentHandler(content);
        var sut = CreateClient(handler);

        var act = () => sut.GetDocumentFileBytes("1234567", "0001-24-000001", "big.bin");

        var thrown = await act.Should().ThrowAsync<SecResponseTooLargeException>();
        thrown.Which.StatusCode.Should().Be(HttpStatusCode.OK);
        thrown.Which.HttpRequestError.Should().Be(HttpRequestError.ConfigurationLimitExceeded);
        thrown.Which.LimitBytes.Should().Be(LimitBytes);
        handler.CallCount.Should().Be(1, "a buffer overflow is not a transient network error");
        content.WasRead.Should().BeFalse("Content-Length already exceeds the ceiling");
    }

    [Fact]
    public async Task GetDocumentFileBytes_OversizedChunkedBody_ThrowsWithoutRetrying()
    {
        var handler = new FixedContentHandler(new ChunkedContent(new byte[LimitBytes + 1]));
        var sut = CreateClient(handler);

        var act = () => sut.GetDocumentFileBytes("1234567", "0001-24-000001", "big.bin");

        var thrown = await act.Should().ThrowAsync<SecResponseTooLargeException>();
        thrown.Which.StatusCode.Should().Be(HttpStatusCode.OK);
        handler.CallCount.Should().Be(1, "a chunked overflow is not retried");
    }

    [Fact]
    public async Task GetDocumentFileBytes_BodyAtLimit_RoundTrips()
    {
        var payload = new byte[LimitBytes];
        payload[0] = 0x2A;
        payload[^1] = 0x7F;
        var handler = new FixedContentHandler(new ByteArrayContent(payload));
        var sut = CreateClient(handler);

        var bytes = await sut.GetDocumentFileBytes("1234567", "0001-24-000001", "ok.bin");

        bytes.Should().Equal(payload);
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetDocumentFileBytes_NotFound_StillReturnsEmptyArray()
    {
        var handler = new StatusHandler(HttpStatusCode.NotFound);
        var sut = CreateClient(handler);

        var bytes = await sut.GetDocumentFileBytes("1234567", "0001-24-000001", "missing.xml");

        bytes.Should().BeEmpty();
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetDocumentFileBytes_StalledBody_HitsHttpClientTimeout()
    {
        var handler = new FixedContentHandler(new StallContent());
        var httpClient = new HttpClient(handler);
        var sut = CreateClient(httpClient);
        httpClient.Timeout = TimeSpan.FromMilliseconds(250);

        var act = () => sut.GetDocumentFileBytes("1234567", "0001-24-000001", "stall.bin");

        await act.Should().ThrowAsync<TaskCanceledException>();
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task Constructor_MaxResponseMegabytes2048_FallsBackTo256MiBWithoutThrowing()
    {
        var content = new UnreadOversizedContent(256L * 1024 * 1024 + 1);
        var handler = new FixedContentHandler(content);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string>
                {
                    ["Sec:ContactEmail"] = "test@example.com",
                    ["Sec:RateLimitPauseSeconds"] = "0",
                    ["Sec:MaxResponseMegabytes"] = "2048",
                }
            )
            .Build();

        var create = () =>
            new SecEdgarClient(
                new HttpClient(handler),
                Substitute.For<ILogger<SecEdgarClient>>(),
                config
            );

        var sut = create.Should().NotThrow().Subject;
        var act = () => sut.GetDocumentFileBytes("1234567", "0001-24-000001", "big.bin");
        var thrown = await act.Should().ThrowAsync<SecResponseTooLargeException>();
        thrown.Which.LimitBytes.Should().Be(256L * 1024 * 1024);
        handler.CallCount.Should().Be(1);
        content.WasRead.Should().BeFalse();
    }

    [Fact]
    public async Task GetDocumentFileBytes_MidBodyReset_RetriesAndReturnsBytes()
    {
        var payload = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var handler = new ResetThenOkHandler(payload);
        var sut = CreateClient(handler);

        var bytes = await sut.GetDocumentFileBytes("1234567", "0001-24-000001", "reset.bin");

        bytes.Should().Equal(payload);
        handler.CallCount.Should().Be(2, "a mid-body reset is still a transient read failure");
    }

    private static SecEdgarClient CreateClient(HttpMessageHandler handler) =>
        CreateClient(new HttpClient(handler));

    private static SecEdgarClient CreateClient(HttpClient httpClient)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string>
                {
                    ["Sec:ContactEmail"] = "test@example.com",
                    ["Sec:RateLimitPauseSeconds"] = "0",
                    ["Sec:MaxResponseMegabytes"] = LimitMegabytes.ToString(),
                }
            )
            .Build();
        return new SecEdgarClient(httpClient, Substitute.For<ILogger<SecEdgarClient>>(), config);
    }

    private sealed class FixedContentHandler : HttpMessageHandler
    {
        private readonly HttpContent _content;
        public int CallCount { get; private set; }

        public FixedContentHandler(HttpContent content) => _content = content;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            CallCount++;
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = _content }
            );
        }
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        public int CallCount { get; private set; }

        public StatusHandler(HttpStatusCode statusCode) => _statusCode = statusCode;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(_statusCode));
        }
    }

    private sealed class ResetThenOkHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;
        public int CallCount { get; private set; }

        public ResetThenOkHandler(byte[] payload) => _payload = payload;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            CallCount++;
            if (CallCount == 1)
            {
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(new ResetAfterFirstByteStream()),
                    }
                );
            }

            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_payload),
                }
            );
        }
    }

    private sealed class UnreadOversizedContent : HttpContent
    {
        public bool WasRead { get; private set; }

        public UnreadOversizedContent(long length) => Headers.ContentLength = length;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
        {
            WasRead = true;
            throw new InvalidOperationException("the body must not be read");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = Headers.ContentLength ?? 0;
            return true;
        }
    }

    private sealed class ChunkedContent : HttpContent
    {
        private readonly byte[] _bytes;

        public ChunkedContent(byte[] bytes) => _bytes = bytes;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
            stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class StallContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) =>
            Task.Delay(Timeout.Infinite);

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext context,
            CancellationToken cancellationToken
        ) => Task.Delay(Timeout.Infinite, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ResetAfterFirstByteStream : Stream
    {
        private bool _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_sent)
                throw new IOException("connection reset mid-body");
            _sent = true;
            buffer[offset] = 0x01;
            return 1;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => Task.FromResult(Read(buffer, offset, count));

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (_sent)
                throw new IOException("connection reset mid-body");
            _sent = true;
            buffer.Span[0] = 0x01;
            return ValueTask.FromResult(1);
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
