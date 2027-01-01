using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class HybridChunkSearcherRepeatedReportTests
{
    private static readonly DateTime MainDay = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Main = Guid.NewGuid();
    private static readonly Guid Copy = Guid.NewGuid();

    private static Chunk Hit(Guid document, string text, int line = 1, string ticker = "AAA") =>
        new()
        {
            DocumentId = document,
            DocumentType = DocumentType.EsefAnnualReport,
            Ticker = ticker,
            ReportingDate = document == Main ? MainDay : MainDay.AddDays(1),
            StartLineNumber = line,
            Content = text,
        };

    [Theory]
    [InlineData(SearchMatch.Ranked)]
    [InlineData(SearchMatch.Phrase)]
    public async Task RankTwoCopyBeatsRankEightyMainOnADifferentPassage(SearchMatch match)
    {
        var other = Hit(Guid.NewGuid(), "another filing", ticker: "BBB");
        other.DocumentType = DocumentType.TenK;
        var best = Hit(Copy, "liquidity covenant", 83);
        var main = Hit(Main, "covenant limits", 850);
        var fillers = Enumerable
            .Range(0, 77)
            .Select(i => Hit(Guid.NewGuid(), $"report {i}", ticker: "CCC"))
            .ToArray();
        var repo = new Pool([other, best, .. fillers, main]);
        var result = await Searcher(repo).Search("covenant", 100, match: match);
        Assert.Equal(79, result.Count);
        Assert.Same(best, result[1]);
        Assert.DoesNotContain(main, result);
        Assert.Equal(83, result[1].StartLineNumber);
        Assert.Equal(MainDay.AddDays(1), result[1].ReportingDate);
        Assert.Equal(Copy, result[1].DocumentId);
        Assert.Equal(79, Assert.Single(repo.Lookups).Count);
        Assert.DoesNotContain(other.DocumentId, repo.Lookups[0]);
    }

    [Theory]
    [InlineData("cash commitments", 11, true)]
    [InlineData("cash commitments", 12, false)]
    [InlineData("Cash commitments", 11, false)]
    public async Task MainMustHaveTheWinningPassageAndKeepsItsOwnRank(
        string text,
        int line,
        bool preferMain
    )
    {
        var winner = Hit(Copy, "cash commitments", 11);
        var intervening = Hit(Guid.NewGuid(), "other", ticker: "BBB");
        var secondary = Hit(Copy, "shared", 13);
        var main = Hit(Main, text, line);
        var common = Hit(Main, "shared", 13);
        var repo = new Pool([winner, intervening, secondary, main, common]);

        var results = await Searcher(repo).Search("cash", 5);

        Assert.Equal(
            preferMain
                ? new[] { intervening, main, common }
                : new[] { winner, intervening, secondary },
            results
        );
    }

    [Fact]
    public async Task ManyLinkedSourcesCannotDisplaceACorrectionOrConsumeTheCompanyCap()
    {
        var winner = Hit(Copy, "additional disclosure");
        var correction = Hit(Guid.NewGuid(), "earnings 1251");
        var copies = Enumerable
            .Range(0, 25)
            .Select(i => Hit(Guid.NewGuid(), $"alternate {i}"))
            .ToArray();
        var repo = new Pool([winner, .. copies, Hit(Main, "earnings 1250"), correction]);
        foreach (var hit in copies)
            repo.Links[hit.DocumentId] = new StandingReport(Main, MainDay);

        var results = await Searcher(repo).Search("earnings", 2, maxResultsPerCompany: 2);
        Assert.Equal(new[] { winner, correction }, results);
        Assert.Single(repo.Lookups);
    }

    [Fact]
    public async Task CoRegistrantPassageUsesMainDayWithoutChangingTheReturnedCopy()
    {
        var winner = Hit(Copy, "shared paragraph", 31);
        var other = Hit(Guid.NewGuid(), winner.Content, 31, "BBB");
        other.ReportingDate = MainDay;
        var correction = Hit(Guid.NewGuid(), "different paragraph", 31, "BBB");
        var results = await Searcher(new Pool([winner, other, correction])).Search("paragraph", 3);
        Assert.Equal(new[] { winner, correction }, results);
        Assert.Equal(MainDay.AddDays(1), winner.ReportingDate);
    }

    [Fact]
    public async Task SparseCheckUsesOneSourceAndReconsidersTheBroaderPool()
    {
        var first = Hit(Copy, "first");
        var main = Hit(Main, "different");
        var other = Hit(Guid.NewGuid(), "broad", ticker: "BBB");
        var match = Hit(Main, "first");
        var repo = new Pool([first, main]) { Broader = [other, match] };
        var results = await Searcher(repo).Search("first disclosure", 3, disjunctiveFallback: true);
        Assert.Equal(new[] { main, other, match }, results);
        Assert.Equal(1, repo.Broadened);
        Assert.Equal(2, repo.Lookups.Count);
    }

    [Fact]
    public async Task DistinctPassagesOfLosingCopiesDoNotSatisfyTheSparseCount()
    {
        var first = Hit(Copy, "first");
        var other = Hit(Guid.NewGuid(), "broad");
        var repo = new Pool([first, Hit(Main, "different")]) { Broader = [other] };
        var results = await Searcher(repo).Search("first disclosure", 2, disjunctiveFallback: true);
        Assert.Equal(new[] { first, other }, results);
        Assert.Equal(1, repo.Broadened);
        var full = new Pool([first, Hit(Main, "different"), other]);
        Assert.Equal(
            results,
            await Searcher(full).Search("first disclosure", 2, disjunctiveFallback: true)
        );
        Assert.Single(full.Lookups);
        Assert.Equal(0, full.Broadened);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FusionChoosesOnceAcrossArmsAndPrefersMainOnlyOnAGenuineTie(bool tie)
    {
        var copy = Hit(Copy, "keyword disclosure");
        copy.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var main = Hit(Main, "semantic disclosure");
        main.Id = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var repo = new Pool([copy]);
        var results = await Searcher(repo, tie ? [main] : [main, copy]).Search("earnings", 5);
        Assert.Same(tie ? main : copy, Assert.Single(results));
        Assert.Single(repo.Lookups);
    }

    // 1/66 + 1/99 and 1/72 + 1/88 are both 5/198, but the first sum is one bit larger.
    [Fact]
    public async Task EqualFusedScoresOfOtherRanksAreATieDespiteRounding()
    {
        var copy = Hit(Copy, "keyword disclosure");
        var main = Hit(Main, "semantic disclosure");

        var results = await Searcher(new Pool(Ranked(5, 11)), Ranked(38, 27))
            .Search("earnings", 100);

        Assert.Contains(main, results);
        Assert.DoesNotContain(copy, results);

        List<Chunk> Ranked(int copyAt, int mainAt) =>
            Enumerable
                .Range(0, 40)
                .Select(rank =>
                    rank == copyAt ? copy
                    : rank == mainAt ? main
                    : Hit(Guid.NewGuid(), $"report {copyAt} {rank}", ticker: $"T{copyAt}{rank}")
                )
                .ToList();
    }

    // The first vector ranking names a passage that was replaced before it was read. Only the ranking
    // that could be read whole chooses the source, and by its scores: the main copy wins the tie.
    [Fact]
    public async Task PassagesReplacedMidSearchAreRankedAgainBeforeTheSourceIsChosen()
    {
        var copy = Hit(Copy, "keyword disclosure");
        copy.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var main = Hit(Main, "semantic disclosure");
        main.Id = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var repo = new Pool([copy]);
        var vectors = Vectors(
            [main],
            [
                [Guid.NewGuid()],
            ]
        );

        var results = await Searcher(repo, [main], vectors).Search("earnings", 5);

        Assert.Same(main, Assert.Single(results));
        Assert.Equal(2, vectors.Rankings);
        Assert.Single(repo.Lookups);
    }

    [Fact]
    public async Task PassagesReplacedMidSearchAfterATimeoutAreNotRankedAgain()
    {
        var copy = Hit(Copy, "first disclosure");
        var main = Hit(Main, "second disclosure");
        var repo = new Pool([]) { Cold = true };
        var vectors = Vectors(
            [],
            [
                [Guid.NewGuid(), copy.Id, main.Id],
            ]
        );

        var outcome = await Searcher(repo, [copy, main], vectors).SearchDetailed("earnings", 5);

        Assert.Same(copy, Assert.Single(outcome.Chunks));
        Assert.True(outcome.Incomplete);
        Assert.Equal(1, vectors.Rankings);
    }

    private static StubEmbeddingRepository Vectors(
        List<Chunk> ranked,
        List<List<Guid>> earlierRankings
    ) => new(ranked.Select(chunk => chunk.Id).ToList(), earlierRankings: earlierRankings);

    [Fact]
    public async Task ExcludedOrWrongFormVectorHitsCannotChooseTheSource()
    {
        var copy = Hit(Copy, "allowed");
        var excluded = Hit(Main, "excluded", ticker: "DROP");
        var wrong = Hit(Guid.NewGuid(), "wrong");
        wrong.DocumentType = DocumentType.EsefReport;
        var repo = new Pool([copy]);
        var results = await Searcher(repo, [excluded, wrong])
            .Search(
                "earnings",
                5,
                excludeTickers: ["drop"],
                documentTypes: [DocumentType.EsefAnnualReport, DocumentType.TenK]
            );
        Assert.Same(copy, Assert.Single(results));
        Assert.Equal(new[] { Copy }, Assert.Single(repo.Lookups));
    }

    [Fact]
    public async Task WarmRetryUsesTheSameSelectionAndCancellationReachesLookup()
    {
        var copy = Hit(Copy, "winning passage");
        var repo = new Pool([copy, Hit(Main, "other")]) { Cold = true };
        Assert.Same(copy, Assert.Single(await Searcher(repo).Search("earnings", 5)));
        Assert.Single(repo.Lookups);
        using var cts = new CancellationTokenSource();
        repo.BeforeLookup = cts.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Searcher(repo).Search("earnings", 5, cancellationToken: cts.Token)
        );
    }

    [Fact]
    public async Task OtherFormsAndExplicitScopesDoNotRequestMarks()
    {
        var ordinary = Hit(Guid.NewGuid(), "ordinary");
        ordinary.DocumentType = DocumentType.TenK;
        var repo = new Pool([ordinary]);
        Assert.Same(ordinary, Assert.Single(await Searcher(repo).Search("earnings", 1)));
        Assert.Empty(repo.Lookups);
        var scoped = new Pool([Hit(Copy, "copy")]);
        await Searcher(scoped).Search("earnings", 1, documentId: Copy);
        await Searcher(scoped).Search("earnings", 1, ticker: "AAA");
        Assert.Empty(scoped.Lookups);
    }

    private static HybridChunkSearcher Searcher(
        Pool repo,
        List<Chunk> vector = null,
        StubEmbeddingRepository vectors = null
    )
    {
        var client = Substitute.For<IEmbeddingClient>();
        client.IsEnabled.Returns(vector != null);
        client
            .GenerateEmbedding(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new float[] { 1, 0 }));
        repo.Vector = vector ?? [];
        return new HybridChunkSearcher(
            repo,
            vectors ?? new StubEmbeddingRepository(repo.Vector.Select(c => c.Id).ToList()),
            client,
            Options.Create(new HybridSearchOptions { VectorSource = VectorSource.Table }),
            Options.Create(new EmbeddingConfig { ModelName = "test" }),
            NullLogger<HybridChunkSearcher>.Instance
        );
    }

    private sealed class Pool(List<Chunk> ranked) : ChunkRepository(null)
    {
        public Dictionary<Guid, StandingReport> Links { get; } =
            new() { [Copy] = new StandingReport(Main, MainDay) };
        public List<IReadOnlyCollection<Guid>> Lookups { get; } = [];
        public Action BeforeLookup { get; set; }
        public List<Chunk> Broader { get; init; } = [];
        public List<Chunk> Vector { get; set; } = [];
        public int Broadened { get; private set; }
        public bool Cold { get; set; }

        public override Task<Dictionary<Guid, StandingReport>> GetStandingReports(
            IReadOnlyCollection<Guid> documentIds,
            CancellationToken cancellationToken
        )
        {
            Lookups.Add(documentIds);
            BeforeLookup?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                Links
                    .Where(link => documentIds.Contains(link.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value)
            );
        }

        public override IQueryable<Chunk> GetAll() => new TestAsyncEnumerable<Chunk>(Vector);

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
        )
        {
            if (Cold)
            {
                Cold = false;
                throw new ChunkSearchTimeoutException("cold", new TimeoutException());
            }
            if (!conjunctive)
                Broadened++;
            return Task.FromResult(
                (conjunctive ? ranked : ranked.Concat(Broader)).Take(maxResults).ToList()
            );
        }

        public override Task<List<Chunk>> PhraseSearch(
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
        ) => Task.FromResult(ranked.Take(maxResults).ToList());
    }
}
