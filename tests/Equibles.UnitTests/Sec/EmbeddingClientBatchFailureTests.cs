using System.Net;
using System.Text;
using Equibles.Sec.BusinessLogic.Embeddings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class EmbeddingClientBatchFailureTests
{
    [Fact]
    public async Task GenerateEmbeddings_ServerUnreachable_ReturnsPositionalNullsWithoutThrowing()
    {
        // Contract: one bad chunk (or a whole unreachable server) must never abort the batch — the
        // caller relies on a positionally-aligned list with null entries for the failures so the
        // backfill keeps draining and re-attempts them next cycle. The batched OpenAI request fails,
        // the per-text fallback fails per text, and the client still returns one entry per input.
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(new HttpClient(new ThrowingHandler()));

        var client = new EmbeddingClient(
            factory,
            Options.Create(
                new EmbeddingConfig
                {
                    Enabled = true,
                    BaseUrl = "http://embedding-server:11434",
                    ModelName = "qwen3-embedding:0.6b",
                    Provider = EmbeddingProvider.OpenAI,
                }
            ),
            NullLogger<EmbeddingClient>.Instance
        );

        var result = await client.GenerateEmbeddings(["a", "b", "c"]);

        result.Should().HaveCount(3);
        result.Should().OnlyContain(e => e == null);
    }

    [Fact]
    public async Task GenerateEmbeddings_OpenAiSingleton_HttpFailure_SendsOneRequestReturnsNullAndLogsOneWarning()
    {
        var handler = new CountingHandler(
            (_, _) =>
                Task.FromException<HttpResponseMessage>(new HttpRequestException("Upstream 503"))
        );
        var logger = new RecordingLogger<EmbeddingClient>();
        var client = NewClient(handler, EmbeddingProvider.OpenAI, logger);

        var result = await client.GenerateEmbeddings(["only"]);

        result.Should().Equal((float[])null);
        handler.CallCount.Should().Be(1);
        logger.WarningCount.Should().Be(1);
    }

    [Theory]
    [InlineData("{\"data\":[]}")]
    [InlineData("{\"data\":null}")]
    [InlineData("{}")]
    [InlineData("{\"data\":[{\"index\":0}]}")]
    [InlineData("{\"data\":[{\"index\":1,\"embedding\":[0.1]}]}")]
    public async Task GenerateEmbeddings_OpenAiSingleton_MalformedResponse_SendsOneRequestReturnsNullAndLogsOneWarning(
        string responseJson
    )
    {
        var handler = new CountingHandler(
            (_, _) =>
                Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            responseJson,
                            Encoding.UTF8,
                            "application/json"
                        ),
                    }
                )
        );
        var logger = new RecordingLogger<EmbeddingClient>();
        var client = NewClient(handler, EmbeddingProvider.OpenAI, logger);

        var result = await client.GenerateEmbeddings(["only"]);

        result.Should().Equal((float[])null);
        handler.CallCount.Should().Be(1);
        logger.WarningCount.Should().Be(1);
    }

    [Fact]
    public async Task GenerateEmbeddings_OpenAiMultiItemBatch_PoisonInput_FallsBackPerTextAndPreservesAlignment()
    {
        var handler = new CountingHandler(
            async (request, ct) =>
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                if (body.Contains("poison", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"index\":0,\"embedding\":[0.25,0.75]}]}",
                        Encoding.UTF8,
                        "application/json"
                    ),
                };
            }
        );
        var logger = new RecordingLogger<EmbeddingClient>();
        var client = NewClient(handler, EmbeddingProvider.OpenAI, logger);

        var result = await client.GenerateEmbeddings(["good", "poison"]);

        handler.CallCount.Should().Be(3);
        result.Should().HaveCount(2);
        result[0].Should().Equal(0.25f, 0.75f);
        result[1].Should().BeNull();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task GenerateEmbeddings_OpenAi_CallerCancellation_PropagatesWithZeroWarningsAndNoFallback(
        int batchSize
    )
    {
        using var cts = new CancellationTokenSource();
        var handler = new CountingHandler(
            (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
        );
        var logger = new RecordingLogger<EmbeddingClient>();
        var client = NewClient(handler, EmbeddingProvider.OpenAI, logger);
        var texts = Enumerable.Range(0, batchSize).Select(i => $"text-{i}").ToList();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GenerateEmbeddings(texts, cts.Token)
        );

        handler.CallCount.Should().Be(1);
        logger.WarningCount.Should().Be(0);
    }

    [Fact]
    public async Task GenerateEmbeddings_Ollama_CallerCancellation_PropagatesWithZeroWarnings()
    {
        using var cts = new CancellationTokenSource();
        var handler = new CountingHandler(
            (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
        );
        var logger = new RecordingLogger<EmbeddingClient>();
        var client = NewClient(handler, EmbeddingProvider.Ollama, logger);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GenerateEmbeddings(["text"], cts.Token)
        );

        handler.CallCount.Should().Be(1);
        logger.WarningCount.Should().Be(0);
    }

    private static EmbeddingClient NewClient(
        HttpMessageHandler handler,
        EmbeddingProvider provider,
        ILogger<EmbeddingClient> logger
    )
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(new HttpClient(handler));

        return new EmbeddingClient(
            factory,
            Options.Create(
                new EmbeddingConfig
                {
                    Enabled = true,
                    BaseUrl = "http://embedding-server:11434",
                    ModelName = "qwen3-embedding:0.6b",
                    Provider = provider,
                }
            ),
            logger
        );
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromException<HttpResponseMessage>(
                new HttpRequestException("Resource temporarily unavailable")
            );
    }

    private sealed class CountingHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond
    ) : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _callCount);
            return respond(request, cancellationToken);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private int _warningCount;
        public int WarningCount => Volatile.Read(ref _warningCount);

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
                Interlocked.Increment(ref _warningCount);
        }
    }
}
