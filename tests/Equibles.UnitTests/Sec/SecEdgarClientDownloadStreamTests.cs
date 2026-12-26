using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class SecEdgarClientDownloadStreamTests
{
    private const string Url = "https://example.test/fees.zip";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadStream_DisposingTheStream_ReleasesItsResponse(bool legacy)
    {
        var response = new Response(HttpStatusCode.OK) { Content = new ByteArrayContent([42]) };
        using var http = new HttpClient(
            new Handler(_ => Task.FromResult<HttpResponseMessage>(response))
        );
        var client = Client(http);

        var stream = legacy
            ? await client.DownloadStream(Url)
            : await client.DownloadStream(Url, CancellationToken.None);
        response.Disposed.Should().BeFalse();
        stream.ReadByte().Should().Be(42);
        if (legacy)
            stream.Dispose();
        else
            await stream.DisposeAsync();

        response.Disposed.Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task DownloadStream_RetriesExhausted_PreservesStatusAndDisposesEachResponse(
        HttpStatusCode status
    )
    {
        var responses = new List<Response>();
        using var http = new HttpClient(
            new Handler(_ =>
            {
                var response = new Response(status)
                {
                    Content = new StringContent("Request Rate Threshold Exceeded"),
                };
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                responses.Add(response);
                return Task.FromResult<HttpResponseMessage>(response);
            })
        );

        var act = () => Client(http).DownloadStream(Url, CancellationToken.None);
        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(status);
        responses.Count.Should().BeGreaterThan(1);
        responses.Should().OnlyContain(response => response.Disposed);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task DownloadStream_StopDuringAdmissionOrBackoff_DoesNotSendAnotherRequest(
        bool host,
        bool admission
    )
    {
        using var stop = new CancellationTokenSource();
        var limiter = new RateLimiter();
        if (admission)
            limiter.PauseFor(TimeSpan.FromMinutes(10));
        var handler = new Handler(_ =>
        {
            var response = new Response(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1));
            return Task.FromResult<HttpResponseMessage>(response);
        });
        using var http = new HttpClient(handler);
        var client = Client(http, limiter, host ? stop.Token : CancellationToken.None);

        var pending = client.DownloadStream(Url, host ? CancellationToken.None : stop.Token);
        pending.IsCompleted.Should().BeFalse();
        stop.Cancel();

        var act = () => pending.WaitAsync(TimeSpan.FromSeconds(5));
        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().Be(admission ? 0 : 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadStream_StopDuringSend_AwaitsAndDisposesLateResponse(bool host)
    {
        using var stop = new CancellationTokenSource();
        var completion = new TaskCompletionSource<HttpResponseMessage>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        CancellationToken sent = default;
        using var http = new HttpClient(
            new Handler(token =>
            {
                sent = token;
                return completion.Task;
            })
        );
        var client = Client(http, host: host ? stop.Token : CancellationToken.None);

        var pending = client.DownloadStream(Url, host ? CancellationToken.None : stop.Token);
        stop.Cancel();
        sent.IsCancellationRequested.Should().BeTrue();
        pending.IsCompleted.Should().BeFalse();
        var response = new Response(HttpStatusCode.OK);
        completion.SetResult(response);

        var act = () => pending.WaitAsync(TimeSpan.FromSeconds(5));
        await act.Should().ThrowAsync<OperationCanceledException>();
        response.Disposed.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadStream_StopDuringAcquisition_CancelsAndDisposesResponse(bool host)
    {
        using var stop = new CancellationTokenSource();
        var content = new WaitingContent();
        var response = new Response(HttpStatusCode.OK) { Content = content };
        using var http = new HttpClient(
            new Handler(_ => Task.FromResult<HttpResponseMessage>(response))
        );
        var client = Client(http, host: host ? stop.Token : CancellationToken.None);

        var pending = client.DownloadStream(Url, host ? CancellationToken.None : stop.Token);
        await content.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();

        var act = () => pending.WaitAsync(TimeSpan.FromSeconds(5));
        await act.Should().ThrowAsync<OperationCanceledException>();
        response.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task DownloadStream_HttpTimeout_PreservesTimeoutCause()
    {
        using var http = new HttpClient(
            new Handler(async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new Response(HttpStatusCode.OK);
            })
        );
        var client = Client(http);
        http.Timeout = TimeSpan.FromMilliseconds(200);

        var act = () => client.DownloadStream(Url, CancellationToken.None);
        (
            await act.Should().ThrowAsync<OperationCanceledException>()
        ).WithInnerException<TimeoutException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadStream_ThresholdAfterTenServerErrors_PausesWithoutRetrying(
        bool legacy
    )
    {
        var limiter = new RateLimiter(maxRequests: 100);
        var response = new Response(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("<title>Request Rate Threshold Exceeded</title>"),
        };
        var handler = AfterServerErrors(response, 10);
        using var http = new HttpClient(handler);
        var client = Client(http, limiter);

        var act = () => Download(client, legacy).WaitAsync(TimeSpan.FromSeconds(5));
        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        handler.Requests.Should().Be(11);
        response.Disposed.Should().BeTrue();
        limiter.IsThrottled.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 10)]
    [InlineData(false, 10)]
    public async Task DownloadStream_StalledForbiddenBody_RemainsForbidden(
        bool legacy,
        int failures
    )
    {
        using var body = new StalledStream();
        var response = new Response(HttpStatusCode.Forbidden) { Content = new StreamContent(body) };
        var handler = AfterServerErrors(response, failures);
        using var http = new HttpClient(handler);
        var client = Client(http);
        http.Timeout = TimeSpan.FromMilliseconds(200);

        var act = () => Download(client, legacy).WaitAsync(TimeSpan.FromSeconds(3));
        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        response.Disposed.Should().BeTrue();
        body.Started.Task.IsCompleted.Should().BeTrue();
        handler.Requests.Should().Be(failures + 1);
    }

    [Theory]
    [InlineData(true, 0, "gzip")]
    [InlineData(false, 0, "deflate")]
    [InlineData(true, 0, "br")]
    [InlineData(false, 0, "zlib")]
    [InlineData(false, 10, "x-gzip")]
    [InlineData(true, 10, "deflate")]
    [InlineData(false, 10, "br")]
    public async Task DownloadStream_ThresholdBeforeBrokenCompressedTail_NotifiesOnce(
        bool legacy,
        int failures,
        string encoding
    )
    {
        var payload = new byte[160 * 1024];
        new Random(17).NextBytes(payload);
        Encoding
            .ASCII.GetBytes("<title>Request Rate Threshold Exceeded</title>")
            .CopyTo(payload, encoding == "zlib" ? 4070 : 0);
        var bytes = Compress(payload, encoding);
        using var wire = new BrokenTail(bytes);
        var forbidden = new Response(HttpStatusCode.Forbidden)
        {
            Content = new StreamContent(wire),
        };
        forbidden.Content.Headers.ContentEncoding.Add(encoding == "zlib" ? "deflate" : encoding);
        var handler = AfterServerErrors(forbidden, failures);
        using var http = new HttpClient(handler);
        var notifier = Substitute.For<ISecRateLimitNotifier>();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string> { ["Sec:RateLimitPauseSeconds"] = "0" }
            )
            .Build();
        var client = new SecEdgarClient(
            http,
            NullLogger<SecEdgarClient>.Instance,
            config,
            notifier
        );

        if (failures == 0)
        {
            await using var success = await Download(client, legacy);
            handler.Requests.Should().Be(2);
        }
        else
        {
            var act = () => Download(client, legacy);
            (await act.Should().ThrowAsync<HttpRequestException>())
                .Which.StatusCode.Should()
                .Be(HttpStatusCode.Forbidden);
            handler.Requests.Should().Be(11);
        }

        await notifier.Received(1).RateLimited(TimeSpan.Zero, Url);
        forbidden.Disposed.Should().BeTrue();
        wire.Faulted.Should().BeFalse();
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 10)]
    [InlineData(false, 10)]
    public async Task DownloadStream_StopDuringForbiddenProbe_DisposesAndCancels(
        bool legacy,
        int failures
    )
    {
        using var stop = new CancellationTokenSource();
        using var body = new StalledStream();
        var response = new Response(HttpStatusCode.Forbidden) { Content = new StreamContent(body) };
        var handler = AfterServerErrors(response, failures);
        using var http = new HttpClient(handler);
        var limiter = new RateLimiter(maxRequests: 100);
        var client = Client(http, limiter, legacy ? stop.Token : CancellationToken.None);

        var pending = Download(client, legacy, stop.Token);
        await body.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();

        var act = () => pending.WaitAsync(TimeSpan.FromSeconds(3));
        await act.Should().ThrowAsync<OperationCanceledException>();
        response.Disposed.Should().BeTrue();
        limiter.IsThrottled.Should().BeFalse();
        handler.Requests.Should().Be(failures + 1);
    }

    [Theory]
    [InlineData(true, 0, null)]
    [InlineData(false, 0, null)]
    [InlineData(true, 10, null)]
    [InlineData(false, 10, null)]
    [InlineData(true, 0, "gzip")]
    [InlineData(false, 0, "gzip")]
    [InlineData(true, 10, "br")]
    [InlineData(false, 10, "deflate")]
    public async Task DownloadStream_UnrelatedOrBrokenPage_StaysForbidden(
        bool legacy,
        int failures,
        string encoding
    )
    {
        var limiter = new RateLimiter(maxRequests: 100);
        var response = new Response(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("Access denied"),
        };
        if (encoding != null)
            response.Content.Headers.ContentEncoding.Add(encoding);
        var handler = AfterServerErrors(response, failures);
        using var http = new HttpClient(handler);
        var client = Client(http, limiter);

        var act = () => Download(client, legacy);
        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        handler.Requests.Should().Be(failures + 1);
        limiter.IsThrottled.Should().BeFalse();
        response.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task DownloadStream_LongGzipComment_BoundsWireBytesEvenWithoutDecodedText()
    {
        var bytes = new byte[128 * 1024];
        new byte[] { 0x1f, 0x8b, 8, 16 }.CopyTo(bytes, 0);
        bytes.AsSpan(10).Fill(65);
        var wire = new CountingStream(bytes);
        var response = new Response(HttpStatusCode.Forbidden) { Content = new StreamContent(wire) };
        response.Content.Headers.ContentEncoding.Add("gzip");
        using var http = new HttpClient(AfterServerErrors(response, 0));
        var act = () => Client(http).DownloadStream(Url, CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        wire.BytesRead.Should().BeInRange(1, 64 * 1024);
        response.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task DownloadStream_ThresholdBeyondDecodedLimit_DoesNotPause()
    {
        var payload = Encoding.ASCII.GetBytes(
            new string('x', 64 * 1024) + "Request Rate Threshold Exceeded"
        );
        var response = new Response(HttpStatusCode.Forbidden)
        {
            Content = new ByteArrayContent(Compress(payload, "gzip")),
        };
        response.Content.Headers.ContentEncoding.Add("gzip");
        using var http = new HttpClient(AfterServerErrors(response, 10));
        var limiter = new RateLimiter(maxRequests: 100);
        var act = () => Client(http, limiter).DownloadStream(Url);

        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        limiter.IsThrottled.Should().BeFalse();
        response.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task GetDocumentFileBytes_NoForbiddenReader_DoesNotDecodeFinalError()
    {
        var response = new Response(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("invalid gzip"),
        };
        response.Content.Headers.ContentEncoding.Add("gzip");
        var handler = AfterServerErrors(response, 10);
        using var http = new HttpClient(handler);
        var act = () => Client(http).GetDocumentFileBytes("1", "2", "file");

        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        handler.Requests.Should().Be(11);
        response.Disposed.Should().BeTrue();
    }

    private static byte[] Compress(byte[] bytes, string encoding)
    {
        using var wire = new MemoryStream();
        using (
            Stream encoder = encoding switch
            {
                "deflate" => new DeflateStream(wire, CompressionLevel.Fastest, true),
                "br" => new BrotliStream(wire, CompressionLevel.Fastest, true),
                "zlib" => new ZLibStream(wire, CompressionLevel.Fastest, true),
                _ => new GZipStream(wire, CompressionLevel.Fastest, true),
            }
        )
            encoder.Write(bytes);
        return wire.ToArray();
    }

    private class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    private sealed class BrokenTail(byte[] bytes) : CountingStream(bytes)
    {
        public bool Faulted { get; private set; }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (BytesRead >= 32 * 1024)
            {
                Faulted = true;
                throw new IOException("connection reset");
            }
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 4096)], cancellationToken);
        }
    }

    private static Task<Stream> Download(
        ISecEdgarClient client,
        bool legacy,
        CancellationToken token = default
    ) => legacy ? client.DownloadStream(Url) : client.DownloadStream(Url, token);

    private static Handler AfterServerErrors(Response response, int failures)
    {
        var attempts = 0;
        return new Handler(_ =>
        {
            attempts++;
            if (attempts <= failures)
                return Task.FromResult<HttpResponseMessage>(
                    new Response(HttpStatusCode.ServiceUnavailable)
                    {
                        Headers = { RetryAfter = new(TimeSpan.Zero) },
                    }
                );
            return Task.FromResult<HttpResponseMessage>(
                attempts == failures + 1 ? response : new Response(HttpStatusCode.OK)
            );
        });
    }

    private static ISecEdgarClient Client(
        HttpClient http,
        RateLimiter limiter = null,
        CancellationToken host = default
    )
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(host);
        return new SecEdgarClient(
            limiter ?? new RateLimiter(maxRequests: 100),
            http,
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder().Build(),
            lifetime
        );
    }

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;
            return send(cancellationToken);
        }
    }

    private sealed class Response(HttpStatusCode status) : HttpResponseMessage(status)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class WaitingContent() : ByteArrayContent(Array.Empty<byte>())
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<Stream> CreateContentReadStreamAsync(
            CancellationToken cancellationToken
        )
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Stream.Null;
        }
    }

    private sealed class StalledStream : MemoryStream
    {
        private readonly TaskCompletionSource<int> _read = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            Started.TrySetResult();
            return new(_read.Task);
        }

        protected override void Dispose(bool disposing)
        {
            _read.TrySetResult(0);
            base.Dispose(disposing);
        }
    }
}
