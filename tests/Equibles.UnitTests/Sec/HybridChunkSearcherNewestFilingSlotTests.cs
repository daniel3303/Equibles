using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class HybridChunkSearcherNewestFilingSlotTests
{
    private const string Query = "effective tax rate change";
    private const string FullMatch = "The effective tax rate rose; the change reflects credits.";
    private const string HalfMatch = "The effective date and the interest rate are unchanged.";
    private const string OneWord = "Interest rate risk is described in Item 3.";

    private static readonly DocumentType[] TenQ = [DocumentType.TenQ];

    [Fact]
    public async Task UndatedCompanySearchByForm_NewestFilingRanksBelow_TakesTheLastResult()
    {
        var old = Enumerable.Range(2020, 3).Select(year => Passage(year, FullMatch)).ToList();
        var newest = Passage(2026, FullMatch);

        var results = await Search([.. old, Passage(2023, FullMatch), newest], TenQ);

        results.Should().Equal(old[0], old[1], newest);
    }

    [Fact]
    public async Task NewestFilingAlreadyReturned_KeepsTheRanking()
    {
        List<Chunk> ranked =
        [
            Passage(2020, FullMatch),
            Passage(2026, HalfMatch),
            Passage(2021, FullMatch),
            Passage(2026, FullMatch),
        ];

        (await Search(ranked, TenQ)).Should().Equal(ranked.Take(3));
    }

    [Theory]
    [InlineData(FullMatch, HalfMatch)] // Weaker than the passage it would replace.
    [InlineData(OneWord, OneWord)] // As strong as that passage, but short of half the words.
    public async Task NewestFilingMatchesPoorly_KeepsTheRanking(string returned, string newest)
    {
        List<Chunk> ranked =
        [
            Passage(2020, FullMatch),
            Passage(2021, returned),
            Passage(2022, returned),
            Passage(2026, newest),
        ];

        (await Search(ranked, TenQ)).Should().Equal(ranked.Take(3));
    }

    [Fact]
    public async Task NewestFilingsBestPassageIsWeak_TakesItsNextOneThatMatches()
    {
        var match = Passage(2026, FullMatch);
        List<Chunk> ranked =
        [
            Passage(2020, FullMatch),
            Passage(2021, FullMatch),
            Passage(2022, FullMatch),
            Passage(2026, OneWord),
            match,
        ];

        (await Search(ranked, TenQ)).Should().Equal(ranked[0], ranked[1], match);
    }

    [Fact]
    public async Task AFilingHoldsTwoResults_GivesUpItsLowerOneFirst()
    {
        var first = Passage(2020, FullMatch);
        var second = Passage(2020, FullMatch + " Credits expire in 2030.", first.DocumentId);
        var other = Passage(2021, FullMatch);
        var newest = Passage(2026, FullMatch);

        var results = await Search([first, second, other, newest], TenQ);

        results.Should().Equal(first, other, newest);
    }

    [Fact]
    public async Task SeveralForms_EachNewestFilingTakesOneResult()
    {
        var best = Passage(2020, FullMatch);
        var quarterly = Passage(2026, FullMatch);
        var annual = Passage(2025, FullMatch, type: DocumentType.TenK);

        var results = await Search(
            [best, Passage(2021, FullMatch), Passage(2022, FullMatch), quarterly, annual],
            [DocumentType.TenQ, DocumentType.TenK]
        );

        results.Should().HaveCount(3).And.Contain([best, quarterly, annual]);
    }

    [Fact]
    public async Task DatedOrFormlessOrMarketWideSearch_KeepsTheRanking()
    {
        List<Chunk> ranked =
        [
            Passage(2020, FullMatch),
            Passage(2021, FullMatch),
            Passage(2022, FullMatch),
            Passage(2026, FullMatch),
        ];
        var expected = ranked.Take(3).ToList();

        (await Search(ranked, TenQ, startDate: new DateOnly(2019, 1, 1))).Should().Equal(expected);
        (await Search(ranked, null)).Should().Equal(expected);
        (await Search(ranked, TenQ, ticker: null)).Should().Equal(expected);
    }

    [Fact]
    public async Task SingleResult_StaysTheBestOne()
    {
        var best = Passage(2020, FullMatch);

        var results = await Search([best, Passage(2026, FullMatch)], TenQ, maxResults: 1);

        results.Should().Equal(best);
    }

    private static Chunk Passage(
        int year,
        string content,
        Guid? documentId = null,
        DocumentType type = null
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            DocumentId = documentId ?? Guid.NewGuid(),
            Ticker = "EXMP",
            DocumentType = type ?? DocumentType.TenQ,
            ReportingDate = new DateTime(year, 5, 1, 0, 0, 0, DateTimeKind.Utc),
            Content = content,
        };

    private static Task<List<Chunk>> Search(
        List<Chunk> ranked,
        DocumentType[] documentTypes,
        int maxResults = 3,
        string ticker = "EXMP",
        DateOnly? startDate = null
    ) =>
        new HybridChunkSearcher(
            new StubChunkRepository(ranked, ranked),
            new StubEmbeddingRepository([]),
            Substitute.For<IEmbeddingClient>(),
            Options.Create(new HybridSearchOptions()),
            Options.Create(new EmbeddingConfig()),
            NullLogger<HybridChunkSearcher>.Instance
        ).Search(
            Query,
            maxResults,
            ticker: ticker,
            documentTypes: documentTypes,
            startDate: startDate
        );
}
