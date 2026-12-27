using System.Linq.Expressions;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

// Where the host has a word list, plain words searched in one document with no other filter are
// ranked over the document's own passages; every other search is the index's, which here always
// finds the same one passage.
public class HybridChunkSearcherOneDocumentTests
{
    private const string FromTheIndex = "found by the index";
    private static readonly Guid Document = Guid.NewGuid();
    private static readonly Lazy<PassageWordCounts> Counted = new(() =>
        PassageWordCounts.Read(
            new StringReader("// Counted\npassages 1000\nwords 5\nunlisted 10\n800 a the\n")
        )
    );

    private readonly CapturingLogger _logger = new();

    [Theory]
    [InlineData(false, "the steakhouse")]
    [InlineData(true, "the steakhouse|a steakhouse|the menu")]
    public async Task Search_PlainWords_RanksThePassagesOfTheDocument(
        bool disjunctiveFallback,
        string expected
    )
    {
        var searcher = NewSearcher(
            new DocumentRepository(Passages("the menu", "cash", "a steakhouse", "the steakhouse"))
        );

        var results = await searcher.Search(
            "the steakhouse",
            5,
            documentId: Document,
            disjunctiveFallback: disjunctiveFallback
        );

        Assert.Equal(expected, Text(results));
    }

    [Fact]
    public async Task Search_CopiesOfOnePassage_DoNotFillTheRequest()
    {
        var passages = Passages("the steakhouse", "the steakhouse", "a steakhouse");
        passages[1].StartLineNumber = passages[0].StartLineNumber;
        var searcher = NewSearcher(new DocumentRepository(passages));

        var results = await searcher.Search(
            "the steakhouse",
            2,
            documentId: Document,
            disjunctiveFallback: true
        );

        Assert.Equal("the steakhouse|a steakhouse", Text(results));
    }

    [Fact]
    public async Task Search_RequestAboveTheCandidatePool_IsFilled()
    {
        var passages = Passages(Enumerable.Repeat("the steakhouse", 130).ToArray());
        var searcher = NewSearcher(new DocumentRepository(passages));

        var results = await searcher.Search("steakhouse", 120, documentId: Document);

        Assert.Equal(Enumerable.Range(0, 120), results.Select(chunk => chunk.Index));
    }

    [Theory]
    [InlineData("cash", "the menu")]
    [InlineData()]
    public async Task Search_NothingFound_IsACompleteEmptyAnswer(params string[] texts)
    {
        var searcher = NewSearcher(new DocumentRepository(Passages(texts)));

        var outcome = await searcher.SearchDetailed(
            "steakhouse",
            5,
            documentId: Document,
            disjunctiveFallback: true
        );

        Assert.Empty(outcome.Chunks);
        Assert.False(outcome.Incomplete);
    }

    [Fact]
    public async Task Search_VectorsRankAPassageWithoutTheWords_FusesIt()
    {
        var passages = Passages("dining rooms", "the steakhouse", "cash");
        var searcher = NewSearcher(
            new DocumentRepository(passages),
            new StubEmbeddingRepository([passages[0].Id, passages[1].Id])
        );

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal("the steakhouse|dining rooms", Text(results));
    }

    [Fact]
    public async Task Search_VectorRankingFails_KeepsTheKeywordRanking()
    {
        var searcher = NewSearcher(
            new DocumentRepository(Passages("cash", "the steakhouse")),
            new StubEmbeddingRepository([], throwOnCorpusSearch: true)
        );

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal("the steakhouse", Text(results));
    }

    // The time limit of the vector ranking holds whether memory or the index ranked the words.
    [Theory]
    [InlineData(true, "the steakhouse")]
    [InlineData(false, FromTheIndex)]
    public async Task Search_VectorRankingTakesTooLong_KeepsTheKeywordRanking(
        bool inMemory,
        string expected
    )
    {
        var passages = Passages("dining rooms", "the steakhouse");
        var searcher = NewSearcher(
            new DocumentRepository(passages),
            inMemory ? Counted : null,
            new StubEmbeddingRepository([passages[0].Id]),
            embeddingTakes: TimeSpan.FromSeconds(20),
            semanticTimeoutSeconds: 1
        );

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal(expected, Text(results));
    }

    [Fact]
    public async Task Search_HostWithoutAWordList_AsksTheIndexAndReadsNoPassage()
    {
        var repository = new DocumentRepository(Passages("the steakhouse"));
        var searcher = NewSearcher(repository, wordCounts: null);

        var results = await searcher.Search("the steakhouse", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
        Assert.Equal(0, repository.Reads);
        Assert.Empty(_logger.Messages);
    }

    [Fact]
    public async Task Search_WordListCannotBeRead_IsLeftToTheIndex()
    {
        var searcher = NewSearcher(
            new DocumentRepository(Passages("the steakhouse")),
            new Lazy<PassageWordCounts>(() => throw new InvalidDataException("damaged"))
        );

        var results = await searcher.Search("the steakhouse", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
    }

    [Fact]
    public async Task Search_SyntaxOfTheIndex_IsLeftToTheIndex()
    {
        var searcher = NewSearcher(new DocumentRepository(Passages("the steakhouse")));

        var results = await searcher.Search("\"the steakhouse\"", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
    }

    [Fact]
    public async Task Search_VeryLongDocument_IsLeftToTheIndex()
    {
        var passages = Passages(Enumerable.Repeat("the steakhouse", 2001).ToArray());
        var searcher = NewSearcher(new DocumentRepository(passages));

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
    }

    [Theory]
    [InlineData("ticker")]
    [InlineData("excluded ticker")]
    [InlineData("kind")]
    [InlineData("company cap")]
    [InlineData("first day")]
    [InlineData("last day")]
    public async Task Search_AnotherFilterBesideTheDocument_IsLeftToTheIndex(string filter)
    {
        var searcher = NewSearcher(new DocumentRepository(Passages("the steakhouse")));

        var results = await searcher.Search(
            "steakhouse",
            5,
            ticker: filter == "ticker" ? "BLMN" : null,
            excludeTickers: filter == "excluded ticker" ? ["AAPL"] : null,
            documentId: Document,
            documentTypes: filter == "kind" ? [DocumentType.TenK] : null,
            maxResultsPerCompany: filter == "company cap" ? 3 : 0,
            startDate: filter == "first day" ? new DateOnly(2026, 1, 1) : null,
            endDate: filter == "last day" ? new DateOnly(2026, 12, 31) : null
        );

        Assert.Equal(FromTheIndex, Text(results));
    }

    [Fact]
    public async Task Search_ReadFails_IsLeftToTheIndex()
    {
        var searcher = NewSearcher(
            new DocumentRepository(_ => throw new InvalidOperationException("connection lost"))
        );

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
    }

    [Fact]
    public async Task Search_ReadTakesTooLong_IsLeftToTheIndex()
    {
        var searcher = NewSearcher(new DocumentRepository(_ => new UnansweredRead<Chunk>()));

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
    }

    // A document whose text was replaced meanwhile has new passages under new ids.
    [Fact]
    public async Task Search_PassagesReplacedBetweenTheTwoReads_IsLeftToTheIndex()
    {
        var searcher = NewSearcher(new DocumentRepository(_ => Passages("the steakhouse")));

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
    }

    // No old passage holds the words, so only the vectors, which know the new ids, show the replacement.
    [Fact]
    public async Task Search_PassagesReplacedBeforeTheVectorsAreRanked_IsLeftToTheIndex()
    {
        var searcher = NewSearcher(
            new DocumentRepository(Passages("dining rooms")),
            new StubEmbeddingRepository([Guid.NewGuid()])
        );

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
    }

    [Fact]
    public async Task Search_ChosenPassagesCannotBeFetched_IsLeftToTheIndex()
    {
        var passages = Passages("the steakhouse");
        var searcher = NewSearcher(
            new DocumentRepository(read =>
                read == 0 ? passages : throw new InvalidOperationException("connection lost")
            )
        );

        var results = await searcher.Search("steakhouse", 5, documentId: Document);

        Assert.Equal(FromTheIndex, Text(results));
    }

    [Fact]
    public async Task Search_CallerCancels_IsNotAnsweredByTheIndex()
    {
        var searcher = NewSearcher(new DocumentRepository(Passages("the steakhouse")));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            searcher.Search(
                "steakhouse",
                5,
                documentId: Document,
                cancellationToken: new CancellationToken(canceled: true)
            )
        );
    }

    // The words themselves are the customer's: only how many the list lacks is counted.
    [Fact]
    public async Task Search_WordOutsideTheWordList_IsCountedWithoutNamingIt()
    {
        var searcher = NewSearcher(new DocumentRepository(Passages("the supercalifragilistic")));

        await searcher.Search("the supercalifragilistic", 5, documentId: Document);

        var line = Assert.Single(_logger.Messages);
        Assert.Contains(
            "1 passages, 1 query words outside the list counted from 1000 passages",
            line
        );
        Assert.DoesNotContain("supercalifragilistic", line);
    }

    private static string Text(List<Chunk> chunks) =>
        string.Join('|', chunks.Select(chunk => chunk.Content));

    private static List<Chunk> Passages(params string[] texts) =>
        texts
            .Select(
                (text, index) =>
                    new Chunk
                    {
                        Id = Guid.NewGuid(),
                        DocumentId = Document,
                        Index = index,
                        StartLineNumber = index + 1,
                        Content = text,
                        DocumentType = DocumentType.TenK,
                        Ticker = "BLMN",
                    }
            )
            .ToList();

    private HybridChunkSearcher NewSearcher(
        ChunkRepository chunkRepository,
        EmbeddingRepository embeddingRepository = null
    ) => NewSearcher(chunkRepository, Counted, embeddingRepository);

    private HybridChunkSearcher NewSearcher(
        ChunkRepository chunkRepository,
        Lazy<PassageWordCounts> wordCounts,
        EmbeddingRepository embeddingRepository = null,
        TimeSpan embeddingTakes = default,
        int semanticTimeoutSeconds = 4
    )
    {
        var embeddingClient = Substitute.For<IEmbeddingClient>();
        embeddingClient.IsEnabled.Returns(embeddingRepository != null);
        embeddingClient
            .GenerateEmbedding(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(embeddingTakes, call.Arg<CancellationToken>());
                return new float[] { 0.1f, 0.2f };
            });

        return new HybridChunkSearcher(
            chunkRepository,
            embeddingRepository,
            embeddingClient,
            Options.Create(
                new HybridSearchOptions { SemanticTimeoutSeconds = semanticTimeoutSeconds }
            ),
            Options.Create(new EmbeddingConfig { ModelName = "test-model" }),
            _logger,
            wordCounts
        );
    }

    // Answers each read of the passages, numbered from 0, with what the test gives for it.
    private sealed class DocumentRepository(Func<int, IEnumerable<Chunk>> passages)
        : ChunkRepository(null)
    {
        public DocumentRepository(List<Chunk> passages)
            : this(_ => passages) { }

        public int Reads { get; private set; }

        public override IQueryable<Chunk> GetAll() =>
            passages(Reads++) switch
            {
                IQueryable<Chunk> read => read,
                var answer => new TestAsyncEnumerable<Chunk>(answer),
            };

        public override Task<List<Chunk>> HybridSearch(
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
        ) => Task.FromResult(Passages(FromTheIndex));
    }

    // A read whose answer does not come before the caller gives up, however late a busy machine
    // fires the caller's timer. Half a minute ends a test whose caller never does.
    private sealed class UnansweredRead<T>()
        : EnumerableQuery<T>([]),
            IQueryable<T>,
            IQueryProvider,
            IAsyncEnumerable<T>
    {
        IQueryProvider IQueryable.Provider => this;

        IQueryable<TElement> IQueryProvider.CreateQuery<TElement>(Expression expression) =>
            new UnansweredRead<TElement>();

        public async IAsyncEnumerator<T> GetAsyncEnumerator(
            CancellationToken cancellationToken = default
        )
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            yield break;
        }
    }

    private sealed class CapturingLogger : ILogger<HybridChunkSearcher>
    {
        public List<string> Messages { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }
}
