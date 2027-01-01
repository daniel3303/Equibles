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
    public async Task Search_ConjunctionAcrossThePzenaBoundary_DoesNotAnswerForMidCap()
    {
        var path = Path.Combine(
            AppContext.BaseDirectory,
            "Sec",
            "Fixtures",
            "FundReports",
            "pzena.md"
        );
        var report = await System.IO.File.ReadAllTextAsync(path);
        var start = report.IndexOf("| Pzena Mid Cap Value Fund | PAGE 2", StringComparison.Ordinal);
        var boundary = report.IndexOf("| ![image]", start, StringComparison.Ordinal);
        var end = report.IndexOf("PZIEX", boundary, StringComparison.Ordinal);
        await SharedPassage(report[start..boundary], report[boundary..end]);

        var result = await Searcher()
            .SearchDetailed("emerging value", 5, Trust, fundSeriesId: Growth);

        result.Chunks.Should().BeEmpty();
        result.Incomplete.Should().BeFalse();
    }

    [Theory]
    [InlineData("fee", "a feeder fund ", "the fee of value")]
    [InlineData("fees", "the fee of growth ", "the fees of value")]
    public async Task Search_KeywordRequiresTheIndexedWord(
        string query,
        string growth,
        string value
    )
    {
        await SharedPassage(growth, value);

        var outcome = await Searcher().SearchDetailed(query, 5, Trust, fundSeriesId: Growth);

        outcome.Chunks.Should().BeEmpty();
        outcome.Incomplete.Should().BeFalse();
    }

    [Theory]
    [InlineData("TRST NCsr fee", "the fee of growth ", "the fee of value", true)]
    [InlineData("TRST N-CSR fee", "the fee of growth ", "N-CSR of value", false)]
    [InlineData("TRST fee", "growth only ", "fee of value", false)]
    [InlineData("long-term", "long range term ", "long-term investment", false)]
    [InlineData("long-term", "long term assets ", "long-term investment", true)]
    [InlineData("annual fees", "annual charges ", "fees of value", false)]
    [InlineData("fee", "fee's paid ", "the fee of value", false)]
    public async Task Search_ConjunctionChecksEachTypedWord(
        string query,
        string growth,
        string value,
        bool answers
    )
    {
        await SharedPassage(growth, value);

        var result = await Searcher().SearchDetailed(query, 5, Trust, fundSeriesId: Growth);

        result
            .Chunks.Select(chunk => chunk.Content)
            .Should()
            .Equal(answers ? [growth.Trim()] : Array.Empty<string>());
    }

    [Fact]
    public async Task Search_WordsPastTheIndexLimit_AreNotRequired()
    {
        await SharedPassage("the fee of growth ", "value");
        var query = "fee".PadRight(ChunkRepository.MaxSearchTextLength) + "value";

        var result = await Searcher().SearchDetailed(query, 5, Trust, fundSeriesId: Growth);

        result.Chunks.Should().ContainSingle().Which.Content.Should().Be("the fee of growth");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_SplitConjunction_RequiresARealAnyWordHit(bool admitted)
    {
        var shared = await SharedPassage("annual charges ", "fees of value");
        _chunks.Keywords = (_, all) => all || admitted ? [shared] : [];

        var result = await Searcher()
            .SearchDetailed(
                "annual fees",
                1,
                Trust,
                disjunctiveFallback: true,
                fundSeriesId: Growth
            );

        _chunks.AnyPasses.Should().Be(1);
        result
            .Chunks.Select(chunk => chunk.Content)
            .Should()
            .Equal(admitted ? ["annual charges"] : Array.Empty<string>());
        result.Incomplete.Should().BeFalse();
    }

    [Fact]
    public async Task Search_AnyWordHitOnAStopWord_ReplenishesWithAFreshMatch()
    {
        var incidental = await SharedPassage("the cost ", "fees of value");
        var lower = await SharedPassage("fees of growth ", "another fund");
        _chunks.Keywords = (_, all) => all ? [] : [incidental, lower];

        var result = await Searcher()
            .SearchDetailed("the fees", 1, Trust, disjunctiveFallback: true, fundSeriesId: Growth);

        result.Chunks.Should().ContainSingle().Which.Content.Should().Be("fees of growth");
        _chunks.AnyPasses.Should().Be(2);
        _embeddings.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData(false, "neither word ", "no overlap", true)]
    [InlineData(false, "the fee ", "no overlap", true)]
    [InlineData(false, "nothing here ", "the fee", false)]
    [InlineData(true, "a feeder fund ", "the fee", false)]
    [InlineData(true, "the cost ", "another charge", true)]
    public async Task Search_IndependentVectorUsesOnlyOwnOrNonlexicalEvidence(
        bool anyWord,
        string growth,
        string value,
        bool answers
    )
    {
        var shared = await SharedPassage(growth, value);
        _chunks.Keywords = (_, all) => !all && anyWord ? [shared] : [];

        var result = await Searcher(new FundEmbeddingRepository([shared.Id]))
            .SearchDetailed("the fee", 5, Trust, disjunctiveFallback: true, fundSeriesId: Growth);

        result
            .Chunks.Select(chunk => chunk.Content)
            .Should()
            .Equal(answers ? [growth.Trim()] : Array.Empty<string>());
        _embeddings.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Search_CorpusCannotReintroduceARejectedConjunctionOnTheNextLook()
    {
        var shared = await SharedPassage("annual charges ", "fees of value");
        _chunks.Keywords = (_, all) => all ? [shared] : [];

        var result = await Searcher(new FundEmbeddingRepository([shared.Id]))
            .SearchDetailed(
                "annual fees",
                1,
                Trust,
                disjunctiveFallback: true,
                fundSeriesId: Growth
            );

        _chunks.AnyPasses.Should().Be(1);
        result.Chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task Search_WarmConjunction_DoesNotAcceptAPartialWord()
    {
        var mixed = await SharedPassage("feeder fund ", "fee of value");
        var verified = await SharedPassage("fee of growth ", "other fund");
        var calls = 0;
        _chunks.Keywords = (_, _) =>
            calls++ == 0 ? throw new ChunkSearchTimeoutException("cold", null) : [mixed, verified];

        var result = await Searcher().SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        result.Chunks.Should().ContainSingle().Which.Content.Should().Be("fee of growth");
        result.Incomplete.Should().BeFalse();
    }

    [Fact]
    public async Task Search_PhrasePartial_KeepsOnlyTheIntactPhrase()
    {
        var mixed = await SharedPassage("annual ", "fees of value");
        var verified = await SharedPassage("annual fees of growth ", "other fund");
        _chunks.OnLook = (fund, _) =>
            fund.OwnChunkIds == null
                ? Task.FromResult<List<Chunk>>([])
                : throw new ChunkSearchTimeoutException("partial", null, [mixed, verified]);

        var result = await Searcher()
            .SearchDetailed(
                "annual fees",
                5,
                Trust,
                match: SearchMatch.Phrase,
                fundSeriesId: Growth
            );

        result.Chunks.Should().ContainSingle().Which.Content.Should().Be("annual fees of growth");
        result.Incomplete.Should().BeTrue();
        _embeddings.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(VectorSource.Pool)]
    [InlineData(VectorSource.Table)]
    public async Task Search_FusionDoesNotExcuseAnUnprovedConjunction(VectorSource source)
    {
        var shared = await SharedPassage("annual charges ", "fees of value");
        _options.VectorSource = source;
        var vectors = new FundEmbeddingRepository([shared.Id]);

        var result = await Searcher(vectors)
            .SearchDetailed("annual fees", 5, Trust, fundSeriesId: Growth);

        result.Chunks.Should().BeEmpty();
        _embeddings.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Search_StopWordOnlyPoolReranking_CannotAdmitAMixedPassage()
    {
        var shared = await SharedPassage("the cost ", "another charge");
        _chunks.Keywords = (_, all) => all ? [] : [shared];
        _options.VectorSource = VectorSource.Pool;

        var result = await Searcher(new FundEmbeddingRepository([shared.Id]))
            .SearchDetailed("the fee", 5, Trust, disjunctiveFallback: true, fundSeriesId: Growth);

        result.Chunks.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_UnsupportedKeywordSyntax_LeavesOnlyVerifiedPassages(bool hasWhole)
    {
        await SharedPassage("the fee ", "of value");
        if (hasWhole)
            await OwnPassage("another fee");

        var search = () => Searcher().SearchDetailed("Content:fee", 5, Trust, fundSeriesId: Growth);

        if (!hasWhole)
        {
            await search.Should().ThrowAsync<FundPassagesUnreadException>();
            return;
        }
        var result = await search();
        result.Chunks.Should().ContainSingle().Which.Content.Should().Be("another fee");
        result.Incomplete.Should().BeTrue();
    }

    [Fact]
    public async Task Search_ConjunctivePartial_DroppedLastHitDoesNotProveAnEmptyAnswer()
    {
        var mixed = await SharedPassage("annual charges ", "fees of value");
        _chunks.Keywords = (_, _) => throw new ChunkSearchTimeoutException("cold", null, [mixed]);

        var search = () => Searcher().SearchDetailed("annual fees", 5, Trust, fundSeriesId: Growth);

        await search.Should().ThrowAsync<ChunkSearchTimeoutException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_AnyWordTimeout_KeepsOnlyVerifiedPartials(bool warm)
    {
        var mixed = await SharedPassage("the cost ", "fees of value");
        var verified = await SharedPassage("annual charge ", "other fund");
        _chunks.Keywords = (_, all) =>
        {
            if (all || (warm && _chunks.AnyPasses == 1))
                throw new ChunkSearchTimeoutException("cold", null);
            throw new ChunkSearchTimeoutException("partial", null, [mixed, verified]);
        };

        var result = await Searcher()
            .SearchDetailed(
                "the annual fees",
                5,
                Trust,
                disjunctiveFallback: true,
                fundSeriesId: Growth
            );

        result.Chunks.Should().ContainSingle().Which.Content.Should().Be("annual charge");
        result.Incomplete.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_ReducedPass_UsesOnlyTheTermsItSearched(bool partial)
    {
        const string query = "fee annual expense accounting management";
        var mixed = await SharedPassage("fee of growth ", "annual expense");
        var verified = await SharedPassage("annual charge ", "other fund");
        _chunks.Keywords = (text, _) =>
        {
            if (text == query)
                throw new ChunkSearchTimeoutException("cold", null);
            if (partial)
                throw new ChunkSearchTimeoutException("partial", null, [mixed, verified]);
            return [mixed, verified];
        };

        var result = await Searcher()
            .SearchDetailed(query, 5, Trust, disjunctiveFallback: true, fundSeriesId: Growth);

        result.Chunks.Should().ContainSingle().Which.Content.Should().Be("annual charge");
        result.Incomplete.Should().BeTrue();
    }

    [Fact]
    public async Task Search_NeitherLookEnds_StopsWithinOneBudget()
    {
        await OwnPassage("fee of growth");
        // The first look may take half, so a loaded runner has two seconds to reach either one.
        _options.FundSearchTimeoutSeconds = 4;
        _chunks.OnLook = (_, token) => Hang<List<Chunk>>(token);
        var elapsed = Stopwatch.StartNew();

        var search = () => Searcher().SearchDetailed("fee", 5, Trust, fundSeriesId: Growth);

        await search.Should().ThrowAsync<ChunkSearchTimeoutException>();
        // A second look on a budget of its own would end at six seconds or later.
        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(6));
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
        public Func<string, bool, List<Chunk>> Keywords { get; set; }
        public int AnyPasses { get; private set; }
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
        )
        {
            if (Keywords == null)
                return Look(fund, maxResults, cancellationToken);
            if (fund.OwnChunkIds == null)
                return Task.FromResult<List<Chunk>>([]);
            if (!conjunctive)
                AnyPasses++;
            return Task.FromResult(
                Keywords(searchText, conjunctive)
                    .Where(chunk => fund.OwnChunkIds.Contains(chunk.Id))
                    .Take(maxResults)
                    .ToList()
            );
        }

        public override Task<List<Chunk>> HybridSearchScopedFallback(
            FundPassageScope fund,
            string searchText,
            int maxResults,
            string ticker = null,
            Guid? documentId = null,
            IReadOnlyCollection<DocumentType> documentTypes = null,
            DateOnly? startDate = null,
            DateOnly? endDate = null,
            CancellationToken cancellationToken = default
        ) => Task.FromResult<List<Chunk>>([]);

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
            return Task.FromResult(
                similar.Where(id => fund.OwnChunkIds?.Contains(id) == true).ToList()
            );
        }

        public override IQueryable<Embedding> GetByChunks(IEnumerable<Chunk> chunks) =>
            new TestAsyncEnumerable<Embedding>(
                chunks
                    .Where(chunk => similar.Contains(chunk.Id))
                    .Select(chunk => new Embedding
                    {
                        ChunkId = chunk.Id,
                        Model = "test-model",
                        Vector = new Pgvector.Vector(new ReadOnlyMemory<float>([0.1f, 0.2f])),
                    })
            );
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
