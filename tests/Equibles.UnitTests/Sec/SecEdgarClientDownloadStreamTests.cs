using System.Net;
using System.Net.Http.Headers;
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

    [Fact]
    public async Task DownloadStream_StalledForbiddenBody_RemainsForbidden()
    {
        var response = new Response(HttpStatusCode.Forbidden)
        {
            Content = new StreamContent(new StalledStream()),
        };
        using var http = new HttpClient(
            new Handler(_ => Task.FromResult<HttpResponseMessage>(response))
        );
        var client = Client(http);
        http.Timeout = TimeSpan.FromMilliseconds(200);

        var act = () =>
            client.DownloadStream(Url, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should()
            .Be(HttpStatusCode.Forbidden);
        response.Disposed.Should().BeTrue();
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
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => new(_read.Task);

        protected override void Dispose(bool disposing)
        {
            _read.TrySetResult(0);
            base.Dispose(disposing);
        }
    }
}
