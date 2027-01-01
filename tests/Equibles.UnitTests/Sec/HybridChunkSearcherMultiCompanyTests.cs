using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class HybridChunkSearcherMultiCompanyTests
{
    [Fact]
    public async Task SearchByCompaniesDetailed_ReusesOneQueryEmbeddingAndPreservesOrder()
    {
        var aaplChunk = new Chunk
        {
            Id = Guid.NewGuid(),
            Ticker = "AAPL",
            Content = "gross margin expanded",
        };
        var msftChunk = new Chunk
        {
            Id = Guid.NewGuid(),
            Ticker = "MSFT",
            Content = "cloud margin rose",
        };
        var chunkRepo = new PerTickerChunkRepository(
            new Dictionary<string, List<Chunk>>
            {
                ["AAPL"] = [aaplChunk],
                ["AMD"] = [],
                ["MSFT"] = [msftChunk],
            }
        );
        var embeddingRepo = new NoOpEmbeddingRepository();
        var embeddingClient = Substitute.For<IEmbeddingClient>();
        embeddingClient.IsEnabled.Returns(true);
        embeddingClient
            .GenerateEmbedding(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new float[] { 0.25f, 0.75f }));

        var searcher = new HybridChunkSearcher(
            chunkRepo,
            embeddingRepo,
            embeddingClient,
            Options.Create(new HybridSearchOptions { VectorSource = VectorSource.Pool }),
            Options.Create(new EmbeddingConfig { ModelName = "test-model" }),
            NullLogger<HybridChunkSearcher>.Instance
        );

        var results = await searcher.SearchByCompaniesDetailed(
            "margin",
            [new("AAPL"), new("AMD"), new("MSFT")],
            maxResultsPerCompany: 2
        );

        results.Select(r => r.Ticker).Should().Equal("AAPL", "AMD", "MSFT");
        results[0].Chunks.Should().Equal(aaplChunk);
        results[1].Chunks.Should().BeEmpty();
        results[1].TimedOut.Should().BeFalse();
        results[2].Chunks.Should().Equal(msftChunk);
        await embeddingClient.Received(1).GenerateEmbedding("margin", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchByCompaniesDetailed_WhenSharedBudgetExpires_MarksRemainingCompaniesTimedOut()
    {
        var aaplChunk = new Chunk
        {
            Id = Guid.NewGuid(),
            Ticker = "AAPL",
            Content = "margin",
        };
        var chunkRepo = new PerTickerChunkRepository(
            new Dictionary<string, List<Chunk>> { ["AAPL"] = [aaplChunk], ["MSFT"] = [] },
            delayByTicker: new Dictionary<string, TimeSpan> { ["MSFT"] = TimeSpan.FromSeconds(10) }
        );
        var embeddingClient = Substitute.For<IEmbeddingClient>();
        embeddingClient.IsEnabled.Returns(false);

        var searcher = new HybridChunkSearcher(
            chunkRepo,
            new NoOpEmbeddingRepository(),
            embeddingClient,
            Options.Create(
                new HybridSearchOptions { Enabled = false, MultiCompanySearchTimeoutSeconds = 1 }
            ),
            Options.Create(new EmbeddingConfig { ModelName = "test-model" }),
            NullLogger<HybridChunkSearcher>.Instance
        );

        var results = await searcher.SearchByCompaniesDetailed(
            "margin",
            [new("AAPL"), new("MSFT"), new("NVDA")],
            maxResultsPerCompany: 2
        );

        results.Select(r => r.Ticker).Should().Equal("AAPL", "MSFT", "NVDA");
        results[0].Chunks.Should().Equal(aaplChunk);
        results[0].TimedOut.Should().BeFalse();
        results[1].TimedOut.Should().BeTrue();
        results[2].TimedOut.Should().BeTrue();
        chunkRepo.SearchedTickers.Should().Equal("AAPL", "MSFT");
    }

    [Fact]
    public async Task SearchByCompaniesDetailed_CallerCancellation_PropagatesImmediately()
    {
        using var cts = new CancellationTokenSource();
        var chunkRepo = new PerTickerChunkRepository(
            new Dictionary<string, List<Chunk>>(),
            onSearch: (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            }
        );
        var embeddingClient = Substitute.For<IEmbeddingClient>();
        embeddingClient.IsEnabled.Returns(false);
        var searcher = new HybridChunkSearcher(
            chunkRepo,
            new NoOpEmbeddingRepository(),
            embeddingClient,
            Options.Create(new HybridSearchOptions { Enabled = false }),
            Options.Create(new EmbeddingConfig { ModelName = "test-model" }),
            NullLogger<HybridChunkSearcher>.Instance
        );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            searcher.SearchByCompaniesDetailed(
                "margin",
                [new("AAPL"), new("MSFT")],
                maxResultsPerCompany: 2,
                cancellationToken: cts.Token
            )
        );
    }

    private sealed class PerTickerChunkRepository(
        Dictionary<string, List<Chunk>> byTicker,
        Dictionary<string, TimeSpan> delayByTicker = null,
        Action<string, CancellationToken> onSearch = null
    ) : ChunkRepository(null)
    {
        public List<string> SearchedTickers { get; } = [];

        public override async Task<List<Chunk>> HybridSearch(
            FundPassageScope fund,
            string searchText,
            int maxResults,
            string ticker = null,
            IReadOnlyCollection<string> excludeTickers = null,
            Guid? documentId = null,
            IReadOnlyCollection<DocumentType> documentTypes = null,
            DateOnly? startDate = null,
            DateOnly? endDate = null,
            bool conjunctive = true,
            int? commandTimeoutSeconds = null,
            CancellationToken cancellationToken = default
        )
        {
            if (conjunctive)
                SearchedTickers.Add(ticker);
            onSearch?.Invoke(ticker, cancellationToken);
            if (delayByTicker != null && delayByTicker.TryGetValue(ticker ?? "", out var delay))
                await Task.Delay(delay, cancellationToken);
            return byTicker.TryGetValue(ticker ?? "", out var list) ? list : [];
        }
    }

    private sealed class NoOpEmbeddingRepository() : EmbeddingRepository(null)
    {
        public override IQueryable<Embedding> GetByChunks(IEnumerable<Chunk> chunks) =>
            Enumerable.Empty<Embedding>().AsQueryable();

        public override Task<List<Guid>> SearchSimilarChunks(
            FundPassageScope fund,
            float[] queryEmbedding,
            string model,
            int maxResults,
            string ticker = null,
            Guid? documentId = null,
            DocumentType documentType = null,
            DateTime? startUtc = null,
            DateTime? endUtc = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult(new List<Guid>());
    }
}
