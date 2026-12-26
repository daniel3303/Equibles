using System.Diagnostics;
using System.Text;
using Equibles.CommonStocks.Data;
using Equibles.Data;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A search about one fund looks twice: in the fund's own passages, then beside them. The two looks share one query
/// vector and one time budget, and what could not be read is never told as "nothing matched".
/// </summary>
public sealed class HybridChunkSearcherFundTests : IDisposable
{
    private const string Growth = "S000000001";
    private const string Value = "S000000002";
    private const string Trust = "TRST";

    private readonly EquiblesFinancialDbContext _db = new(
        new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options,
        new IModuleConfiguration[]
        {
            new CommonStocksModuleConfiguration(),
            new MediaModuleConfiguration(),
            new SecModuleConfiguration(),
            new IgnoreVectors(),
        }
    );
    private readonly FundChunkRepository _chunks = new();
    private readonly IFileManager _files = Substitute.For<IFileManager>();
    private readonly CountingEmbeddingClient _embeddings = new();
    private readonly HybridSearchOptions _options = new();

    public HybridChunkSearcherFundTests() =>
        _files.GetContent(Arg.Any<File>()).Returns(call => call.Arg<File>().FileContent.Bytes);

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Search_BothLooksRankByMeaning_AsksForTheQueryVectorOnce()
    {
        var own = await OwnPassage("fee of growth");
        var vectors = new FundEmbeddingRepository([own.Id]);

        await Searcher(vectors).SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        vectors.Scopes.Should().Be(2);
        _embeddings.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_QueryVectorUnavailable_IsNotAskedForAgain(bool throws)
    {
        var own = await OwnPassage("fee of growth");
        _embeddings.Answer = _ =>
            throws ? throw new HttpRequestException("down") : Task.FromResult<float[]>(null);

        var outcome = await Searcher().SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        _embeddings.Calls.Should().Be(1);
        _chunks.Looks.Should().Be(2);
        outcome.Chunks.Select(chunk => chunk.Id).Should().Equal(own.Id);
        outcome.Incomplete.Should().BeFalse();
    }

    [Fact]
    public async Task Search_SemanticArmOutOfTime_IsNotAskedForAgain()
    {
        await OwnPassage("fee of growth");
        _options.SemanticTimeoutSeconds = 1;
        _embeddings.Answer = Hang<float[]>;

        await Searcher().SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        _embeddings.Calls.Should().Be(1);
        _chunks.Looks.Should().Be(2);
    }

    [Fact]
    public async Task Search_CallerCancelsDuringTheQueryVector_StopsThere()
    {
        await OwnPassage("fee of growth");
        using var caller = new CancellationTokenSource();
        _embeddings.Answer = token =>
        {
            caller.Cancel();
            return Hang<float[]>(token);
        };

        var search = () =>
            Searcher()
                .SearchDetailed(
                    "fee",
                    5,
                    Trust,
                    fundSeriesId: Growth,
                    cancellationToken: caller.Token
                );

        await search.Should().ThrowAsync<OperationCanceledException>();
        _embeddings.Calls.Should().Be(1);
        _chunks.Looks.Should().Be(1);
    }

    [Fact]
    public async Task Search_Phrase_NeverAsksForTheQueryVector()
    {
        await OwnPassage("fee of growth");

        await Searcher()
            .SearchDetailed(
                "fee of growth",
                5,
                Trust,
                match: SearchMatch.Phrase,
                fundSeriesId: Growth
            );

        _chunks.Looks.Should().Be(2);
        _embeddings.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Search_OnlyTheSiblingsPartMatched_IsAProvenEmptyAnswer()
    {
        await SharedPassage("nothing here ", "the fee of value");

        var outcome = await Searcher().SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        outcome.Should().BeEquivalentTo(new ChunkSearchOutcome([], Incomplete: false));
    }

    [Theory]
    [InlineData(SearchMatch.Ranked)]
    [InlineData(SearchMatch.Phrase)]
    public async Task Search_BoundaryPassageUnread_NothingElseFound_SaysSoInsteadOfEmpty(
        SearchMatch match
    )
    {
        await SharedPassage("the fee of growth ", "the fee of value");
        _files.GetContent(Arg.Any<File>()).Returns<byte[]>(_ => throw new IOException("store"));

        var search = () =>
            Searcher().SearchDetailed("fee", 5, Trust, match: match, fundSeriesId: Growth);

        await search.Should().ThrowAsync<FundPassagesUnreadException>();
    }

    [Fact]
    public async Task Search_BoundaryPassageUnread_KeepsTheRestAndTellsItIsIncomplete()
    {
        var shared = await SharedPassage("the fee of growth ", "the fee of value");
        var own = await OwnPassage("another fee of growth");
        _files.GetContent(Arg.Any<File>()).Returns((byte[])null);

        var outcome = await Searcher().SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        outcome.Chunks.Select(chunk => chunk.Id).Should().Equal(own.Id);
        outcome.Incomplete.Should().BeTrue();
        outcome.Unread.Should().BeTrue();
        outcome.Chunks.Should().NotContain(chunk => chunk.Id == shared.Id);
    }

    [Fact]
    public async Task Search_MoreDocumentsToCutThanTheyMayBeRead_TellsItIsIncomplete()
    {
        for (var i = 0; i < 26; i++)
            await SharedPassage($"the fee of growth {i} ", "the fee of value");

        var outcome = await Searcher().SearchDetailed("fee", 30, Trust, fundSeriesId: Growth);

        outcome.Chunks.Should().HaveCount(25);
        outcome.Chunks.Should().OnlyContain(chunk => !chunk.Content.Contains("value"));
        outcome.Incomplete.Should().BeTrue();
        outcome.Unread.Should().BeTrue();
    }

    [Fact]
    public async Task Search_SiblingMatchesRankAboveTheFundsOwn_OwnPassageStillAnswers()
    {
        await SharedPassage("nothing here ", "the fee of value");
        await SharedPassage("nothing here either ", "the fee of value");
        var lower = await SharedPassage("the fee of growth ", "value again");

        var outcome = await Searcher().SearchDetailed("fee", 1, Trust, fundSeriesId: Growth);

        outcome.Chunks.Should().ContainSingle().Which.Id.Should().Be(lower.Id);
        outcome.Chunks[0].Content.Should().Be("the fee of growth");
        outcome.Incomplete.Should().BeFalse();
    }

    [Fact]
    public async Task Search_SiblingMatchesFillEveryLook_IsNotAProvenEmptyAnswer()
    {
        for (var i = 0; i < 6; i++)
            await SharedPassage($"nothing here {i} ", "the fee of value");

        var search = () => Searcher().SearchDetailed("fee", 1, Trust, fundSeriesId: Growth);

        await search.Should().ThrowAsync<ChunkSearchTimeoutException>();
    }

    [Fact]
    public async Task Search_OwnPartHoldsAnotherFormOfTheWord_IsKept()
    {
        var shared = await SharedPassage("the fee of growth ", "the fees of value");

        var outcome = await Searcher().SearchDetailed("fees", 5, Trust, fundSeriesId: Growth);

        outcome.Chunks.Should().ContainSingle().Which.Id.Should().Be(shared.Id);
        outcome.Chunks[0].Content.Should().Be("the fee of growth");
    }

    [Fact]
    public async Task Search_NeitherLookEnds_StopsWithinOneBudget()
    {
        await OwnPassage("fee of growth");
        _options.FundSearchTimeoutSeconds = 1;
        _chunks.OnLook = (_, token) => Hang<List<Chunk>>(token);
        var elapsed = Stopwatch.StartNew();

        var search = () => Searcher().SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        await search.Should().ThrowAsync<ChunkSearchTimeoutException>();
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        _chunks.Looks.Should().Be(2);
    }

    [Fact]
    public async Task Search_FirstLookNeverEnds_LeavesTimeForTheSecond()
    {
        var own = await OwnPassage("fee of growth");
        _options.FundSearchTimeoutSeconds = 2;
        _chunks.OnLook = (fund, token) =>
            fund.OwnChunkIds != null
                ? Hang<List<Chunk>>(token)
                : Task.FromResult<List<Chunk>>([own]);

        var outcome = await Searcher().SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        outcome.Chunks.Should().ContainSingle().Which.Id.Should().Be(own.Id);
        outcome.Incomplete.Should().BeTrue();
        outcome.Unread.Should().BeFalse();
    }

    private static async Task<T> Hang<T>(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        return default;
    }

    private HybridChunkSearcher Searcher(EmbeddingRepository vectors = null) =>
        new(
            _chunks,
            vectors ?? new FundEmbeddingRepository([]),
            _embeddings,
            Options.Create(_options),
            Options.Create(new EmbeddingConfig { ModelName = "test-model" }),
            NullLogger<HybridChunkSearcher>.Instance,
            fundPassages: new FundPassages(
                new DocumentFundSectionRepository(_db),
                new DocumentRepository(_db),
                _files,
                NullLogger<FundPassages>.Instance
            )
        );

    private Task<Chunk> OwnPassage(string text) => AddPassage(text, string.Empty);

    private Task<Chunk> SharedPassage(string growth, string value) => AddPassage(growth, value);

    // One document per passage: the growth fund's text, then the value fund's.
    private async Task<Chunk> AddPassage(string growth, string value)
    {
        var text = growth + value;
        var file = new File
        {
            Name = "report",
            Extension = "txt",
            ContentType = "text/plain",
            FileContent = new FileContent { Bytes = Encoding.UTF8.GetBytes(text) },
        };
        file.FileContent.FileId = file.Id;
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: $"T{_chunks.Ranked.Count}",
            Name: "Example Trust"
        );
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            Issuer = issuer,
            Content = file,
            ContentId = file.Id,
            DocumentType = DocumentType.NCsr,
            ReportingDate = new DateOnly(2026, 11, 6),
        };
        var chunk = new Chunk
        {
            DocumentId = document.Id,
            EndPosition = text.Length,
            StartLineNumber = 1,
            Content = text,
            DocumentType = DocumentType.NCsr,
            Ticker = Trust,
        };
        _db.AddRange(issuer, file, document, chunk, Section(document, Growth, 0, growth.Length));
        if (value.Length > 0)
            _db.Add(Section(document, Value, growth.Length, text.Length));
        await _db.SaveChangesAsync();
        _chunks.Ranked.Add((chunk, IsShared: value.Length > 0));
        return chunk;
    }

    private static DocumentFundSection Section(
        Document document,
        string seriesId,
        int start,
        int end
    ) =>
        new()
        {
            DocumentId = document.Id,
            SeriesId = seriesId,
            StartPosition = start,
            EndPosition = end,
        };

    // Ranks the passages in the order they were added, inside the scope it is asked for.
    private sealed class FundChunkRepository() : ChunkRepository(null)
    {
        public List<(Chunk Chunk, bool IsShared)> Ranked { get; } = [];
        public int Looks => _scopes.Count;
        public Func<FundPassageScope, CancellationToken, Task<List<Chunk>>> OnLook { get; set; }

        private readonly HashSet<FundPassageScope> _scopes = [];

        public override IQueryable<Chunk> GetAll() =>
            new TestAsyncEnumerable<Chunk>(Ranked.Select(passage => passage.Chunk));

        public override Task<List<Chunk>> HybridSearch(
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
        ) => Look(fund, maxResults, cancellationToken);

        public override Task<List<Chunk>> PhraseSearch(
            FundPassageScope fund,
            string phrase,
            int maxResults,
            string ticker = null,
            IReadOnlyCollection<string> excludeTickers = null,
            Guid? documentId = null,
            IReadOnlyCollection<DocumentType> documentTypes = null,
            DateOnly? startDate = null,
            DateOnly? endDate = null,
            int? commandTimeoutSeconds = null,
            CancellationToken cancellationToken = default
        ) => Look(fund, maxResults, cancellationToken);

        private Task<List<Chunk>> Look(
            FundPassageScope fund,
            int maxResults,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            _scopes.Add(fund);
            if (OnLook != null)
                return OnLook(fund, cancellationToken);
            return Task.FromResult(
                Ranked
                    .Where(passage =>
                        fund.OwnChunkIds?.Contains(passage.Chunk.Id) ?? !passage.IsShared
                    )
                    .Select(passage => passage.Chunk)
                    .Take(maxResults)
                    .ToList()
            );
        }
    }

    private sealed class FundEmbeddingRepository(List<Guid> similar) : EmbeddingRepository(null)
    {
        public int Scopes { get; private set; }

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
        )
        {
            Scopes++;
            return Task.FromResult(similar);
        }

        public override IQueryable<Embedding> GetByChunks(IEnumerable<Chunk> chunks) =>
            new TestAsyncEnumerable<Embedding>([]);
    }

    private sealed class CountingEmbeddingClient : IEmbeddingClient
    {
        public int Calls { get; private set; }
        public Func<CancellationToken, Task<float[]>> Answer { get; set; } =
            _ => Task.FromResult(new[] { 0.1f, 0.2f });

        public bool IsEnabled => true;

        public Task<float[]> GenerateEmbedding(
            string text,
            CancellationToken cancellationToken = default
        )
        {
            Calls++;
            return Answer(cancellationToken);
        }

        public Task<List<float[]>> GenerateEmbeddings(
            List<string> texts,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task<int> GetEmbeddingDimension() => throw new NotSupportedException();
    }

    // The in-memory provider has no vector type.
    private sealed class IgnoreVectors : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder) => builder.Ignore<Embedding>();
    }
}
