using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class HybridChunkSearcherRankSemanticallyCancellationTests
{
    [Fact]
    public async Task RankSemantically_CorpusArmCallerCancellation_PropagatesWithoutWarningOrPoolFallback()
    {
        var chunk = new Chunk
        {
            Id = Guid.NewGuid(),
            Ticker = "AAPL",
            Content = "revenue growth",
        };
        var chunkRepo = new StubChunkRepository(bm25Results: [chunk], allChunks: [chunk]);
        using var cts = new CancellationTokenSource();
        var embeddingRepo = new SpyEmbeddingRepository(onCorpusSearch: ct =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new List<Guid>());
        });
        var logger = new RecordingLogger<HybridChunkSearcher>();
        var searcher = NewSearcher(chunkRepo, embeddingRepo, logger: logger);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            searcher.Search("revenue", 5, ticker: "AAPL", cancellationToken: cts.Token)
        );

        embeddingRepo.GetByChunksCalled.Should().BeFalse();
        logger.WarningCount.Should().Be(0);
    }

    [Fact]
    public async Task RankSemantically_PoolArmCallerCancellation_PropagatesWithoutWarning()
    {
        var chunk = new Chunk { Id = Guid.NewGuid(), Content = "revenue growth" };
        var chunkRepo = new StubChunkRepository(bm25Results: [chunk], allChunks: [chunk]);
        var embeddingRepo = new SpyEmbeddingRepository();
        using var cts = new CancellationTokenSource();
        var embeddingClient = Substitute.For<IEmbeddingClient>();
        embeddingClient.IsEnabled.Returns(true);
        embeddingClient
            .GenerateEmbedding(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<float[]>>(call =>
            {
                cts.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return Task.FromResult(new float[] { 0.1f });
            });
        var logger = new RecordingLogger<HybridChunkSearcher>();
        var searcher = NewSearcher(
            chunkRepo,
            embeddingRepo,
            embeddingClient: embeddingClient,
            options: new HybridSearchOptions { VectorSource = VectorSource.Pool },
            logger: logger
        );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            searcher.Search("revenue", 5, cancellationToken: cts.Token)
        );

        logger.WarningCount.Should().Be(0);
    }

    [Fact]
    public async Task RankSemantically_CorpusArmBudgetExpires_SkipsRankPoolAndLogsSingleWarning()
    {
        var chunk = new Chunk
        {
            Id = Guid.NewGuid(),
            Ticker = "AAPL",
            Content = "revenue growth",
        };
        var chunkRepo = new StubChunkRepository(bm25Results: [chunk], allChunks: [chunk]);
        var embeddingRepo = new SpyEmbeddingRepository(onCorpusSearch: async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        });
        var logger = new RecordingLogger<HybridChunkSearcher>();
        var searcher = NewSearcher(
            chunkRepo,
            embeddingRepo,
            options: new HybridSearchOptions
            {
                VectorSource = VectorSource.Auto,
                SemanticTimeoutSeconds = 0,
            },
            logger: logger
        );

        var results = await searcher.Search("revenue", 5, ticker: "AAPL");

        results.Should().ContainSingle().Which.Id.Should().Be(chunk.Id);
        embeddingRepo.GetByChunksCalled.Should().BeFalse();
        logger.WarningCount.Should().Be(1);
    }

    private static HybridChunkSearcher NewSearcher(
        ChunkRepository chunkRepository,
        EmbeddingRepository embeddingRepository,
        IEmbeddingClient embeddingClient = null,
        HybridSearchOptions options = null,
        ILogger<HybridChunkSearcher> logger = null
    )
    {
        if (embeddingClient == null)
        {
            embeddingClient = Substitute.For<IEmbeddingClient>();
            embeddingClient.IsEnabled.Returns(true);
            embeddingClient
                .GenerateEmbedding(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new float[] { 0.1f, 0.2f }));
        }

        return new HybridChunkSearcher(
            chunkRepository,
            embeddingRepository,
            embeddingClient,
            Options.Create(options ?? new HybridSearchOptions()),
            Options.Create(new EmbeddingConfig { ModelName = "test-model" }),
            logger ?? new RecordingLogger<HybridChunkSearcher>()
        );
    }

    private sealed class SpyEmbeddingRepository(
        Func<CancellationToken, Task<List<Guid>>> onCorpusSearch = null
    ) : EmbeddingRepository(null)
    {
        public bool GetByChunksCalled { get; private set; }

        public override Task<List<Guid>> SearchSimilarChunks(
            float[] queryEmbedding,
            string model,
            int maxResults,
            string ticker = null,
            Guid? documentId = null,
            DocumentType documentType = null,
            DateTime? startUtc = null,
            DateTime? endUtc = null,
            CancellationToken cancellationToken = default
        ) =>
            onCorpusSearch != null
                ? onCorpusSearch(cancellationToken)
                : Task.FromResult(new List<Guid>());

        public override IQueryable<Embedding> GetByChunks(IEnumerable<Chunk> chunks)
        {
            GetByChunksCalled = true;
            return new TestAsyncEnumerable<Embedding>([]);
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
