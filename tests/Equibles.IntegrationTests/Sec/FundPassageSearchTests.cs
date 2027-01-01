using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Mcp.Tools;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Pgvector;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A search about one fund of a report that covers two, in every route a search can take. The second of the report's
/// passages holds the end of the first fund and the start of the second; the last is shared by both.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FundPassageSearchTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Growth = "S000000001";
    private const string Value = "S000000002";
    private const string Trust = "TRST";
    private const string Model = "test-model";

    private const string GrowthFee =
        "Growth Fund\n\nThe management fee is 0.10% of growth assets.\n\n";
    private const string GrowthHolding = "Alpha was the largest holding of the year.\n\n";
    private const string ValueFee =
        "Value Fund\n\nThe management fee is 0.90% of value assets.\n\n";
    private const string ValueHolding = "Beta was the largest holding of the year.\n\n";
    private const string Notes = "Notes\n\nThe management fee is paid monthly by the trust.\n";

    [Fact]
    public async Task Search_SplitIndexHit_RequiresTheAnyWordPass()
    {
        await SeedReport();
        var searcher = HybridChunkSearcherFactory.Bm25Only(DbContext, fundPassages: Passages());

        var both = await searcher.Search("Alpha management", 5, Trust, fundSeriesId: Growth);
        var either = await searcher.Search(
            "Alpha management",
            5,
            Trust,
            disjunctiveFallback: true,
            fundSeriesId: Growth
        );

        both.Should().BeEmpty();
        either.Single(chunk => chunk.Index == 1).Content.Should().Be(GrowthHolding.Trim());
    }

    [Theory]
    [InlineData("fees", "nothing here ", "the fee of value", false)]
    [InlineData("securities", "a security of growth ", "the securities of value", true)]
    [InlineData("fees", "the fee of growth ", "the fees of value", true)]
    [InlineData("\"management fees\"", "management of fees ", "management fee of value", false)]
    [InlineData("fees OR securities", "one security ", "the fees of value", true)]
    [InlineData("fees -growth OR securities", "fees of growth ", "securities of value", false)]
    public async Task Search_FallbackChecksTheFundsOwnText(
        string query,
        string growth,
        string value,
        bool answers
    )
    {
        var issuer = await SeedReport();
        var report = AddDocument(issuer, growth + value);
        AddChunk(report, 0, 0, growth.Length + value.Length);
        DbContext.AddRange(
            Declared(report, Growth, "Growth Fund"),
            Declared(report, Value, "Value Fund"),
            Section(report, Growth, 0, growth.Length),
            Section(report, Value, growth.Length, growth.Length + value.Length)
        );
        await DbContext.SaveChangesAsync();
        var sections = new CountingSections(DbContext);
        var timeout = DbContext.Database.GetCommandTimeout();
        var result = await FallbackSearch(sections)
            .SearchDetailed(query, 5, documentId: report.Id, fundSeriesId: Growth);

        sections.Batches.Should().ContainSingle().Which.Should().Equal(growth.Trim());
        DbContext.Database.GetCommandTimeout().Should().Be(timeout);
        result.Incomplete.Should().BeFalse();
        if (answers)
            result.Chunks.Should().ContainSingle().Which.Content.Should().Be(growth.Trim());
        else
            result.Chunks.Should().BeEmpty();
    }

    [Fact]
    public async Task Search_FallbackProvesAllMixedPartsTogether_AndKeepsTheOriginalOrder()
    {
        var issuer = await SeedReport();
        const string first = "no costs here ";
        const string second = "the first fee ";
        const string third = "the second fee ";
        const string value = "fees of value ";
        var report = AddDocument(issuer, first + value + second + value + third + value);
        DbContext.AddRange(
            Declared(report, Growth, "Growth Fund"),
            Declared(report, Value, "Value Fund")
        );
        var start = 0;
        var index = 0;
        foreach (var growth in new[] { first, second, third })
        {
            var end = start + growth.Length + value.Length;
            AddChunk(report, index++, start, end);
            DbContext.AddRange(
                Section(report, Growth, start, start + growth.Length),
                Section(report, Value, start + growth.Length, end)
            );
            start = end;
        }
        await DbContext.SaveChangesAsync();
        var sections = new CountingSections(DbContext);

        var result = await FallbackSearch(sections)
            .SearchDetailed("fees", 5, documentId: report.Id, fundSeriesId: Growth);

        sections
            .Batches.Should()
            .ContainSingle()
            .Which.Should()
            .Equal(first.Trim(), second.Trim(), third.Trim());
        result.Chunks.Select(chunk => chunk.Content).Should().Equal(second.Trim(), third.Trim());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_FailedFallbackProof_CannotProveAnEmptyAnswer(bool whole)
    {
        await SeedReport();
        var sections = new CountingSections(DbContext)
        {
            Proof = _ => throw new InvalidOperationException("proof failed"),
        };

        var search = () =>
            FallbackSearch(sections)
                .SearchDetailed(whole ? "fees" : "value", 5, Trust, fundSeriesId: Growth);

        if (whole)
        {
            var result = await search();
            result.Chunks.Should().ContainSingle().Which.Content.Should().Be(GrowthFee.Trim());
            result.Incomplete.Should().BeTrue();
        }
        else
            await search.Should().ThrowAsync<FundPassagesUnreadException>();
        sections.Batches.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_ProofDeadline_RetainsWholePassagesUnlessCallerCancelled(bool cancel)
    {
        await SeedReport();
        using var caller = new CancellationTokenSource();
        var sections = new CountingSections(DbContext)
        {
            Proof = async token =>
            {
                if (cancel)
                    caller.Cancel();
                await Task.Delay(TimeSpan.FromSeconds(4), token);
                return [];
            },
        };

        var search = () =>
            FallbackSearch(sections)
                .SearchDetailed(
                    "fees",
                    5,
                    Trust,
                    fundSeriesId: Growth,
                    cancellationToken: caller.Token
                );

        if (cancel)
            await search.Should().ThrowAsync<OperationCanceledException>();
        else
        {
            var result = await search();
            result.Chunks.Should().ContainSingle().Which.Content.Should().Be(GrowthFee.Trim());
            result.Incomplete.Should().BeTrue();
        }
        sections.Batches.Should().ContainSingle();
    }

    private HybridChunkSearcher FallbackSearch(CountingSections sections) =>
        HybridChunkSearcherFactory.Bm25Only(
            DbContext,
            fundPassages: Passages(sections),
            chunks: new ColdIndex(DbContext)
        );

    private sealed class CountingSections(EquiblesFinancialDbContext db)
        : DocumentFundSectionRepository(db)
    {
        public List<string[]> Batches { get; } = [];
        public Func<CancellationToken, Task<List<int>>> Proof { get; init; }

        internal override Task<List<int>> MatchingParts(
            string query,
            string[] parts,
            CancellationToken cancellationToken
        )
        {
            Batches.Add(parts);
            return Proof?.Invoke(cancellationToken)
                ?? base.MatchingParts(query, parts, cancellationToken);
        }
    }

    private sealed class ColdIndex(EquiblesFinancialDbContext db) : ChunkRepository(db)
    {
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
        ) =>
            fund.OwnChunkIds != null
                ? throw new ChunkSearchTimeoutException("Cold index", null)
                : Task.FromResult<List<Chunk>>([]);
    }

    [Fact]
    public async Task Search_OneFund_ReturnsItsPassagesThenTheSharedOnesAndNeverASiblings()
    {
        await SeedReport();

        var growth = await Search("management fee", Growth);
        var value = await Search("management fee", Value);

        growth.Select(chunk => chunk.Index).Should().Equal(0, 3);
        growth[0].Content.Should().Contain("0.10%");
        value.Select(chunk => chunk.Index).Should().Equal(1, 3);
        value[0].Content.Should().Contain("0.90%").And.NotContain("Alpha");
    }

    [Fact]
    public async Task Search_OneDocumentWithWordCounts_StillLeavesOutTheSiblingFund()
    {
        await SeedReport();
        var document = await DbContext.Set<Document>().SingleAsync();
        var searcher = HybridChunkSearcherFactory.Bm25Only(
            DbContext,
            PassageWordCounts.Shipped.Value,
            Passages()
        );

        var growth = await searcher.Search(
            "management fee",
            10,
            documentId: document.Id,
            fundSeriesId: Growth
        );

        growth.Select(chunk => chunk.Index).Should().Equal(0, 3);
    }

    [Fact]
    public async Task Search_PassageAcrossTwoFunds_CountsForBothAndIsCutAtTheBoundary()
    {
        await SeedReport();

        var growth = (await Search("largest holding", Growth)).Should().ContainSingle().Subject;
        var value = (await Search("value assets", Value)).Should().ContainSingle().Subject;

        growth.Index.Should().Be(1);
        growth.Content.Should().Be(GrowthHolding.Trim());
        growth.StartLineNumber.Should().Be(5);
        value.Id.Should().Be(growth.Id);
        value.Content.Should().Be(ValueFee.Trim());
        value.StartLineNumber.Should().Be(7);
        (await DbContext.Set<Chunk>().AsNoTracking().SingleAsync(chunk => chunk.Id == value.Id))
            .Content.Should()
            .Be((GrowthHolding + ValueFee).Trim(), "the stored passage stays as it is");
    }

    // The fund's passages are named by id before the index ranks them. Only the scope of its own
    // passages admits one that also holds a sibling's part, so the later look cannot make up for it.
    [Theory]
    [InlineData(SearchMatch.Ranked, 1)]
    [InlineData(SearchMatch.Phrase, 1)]
    [InlineData(SearchMatch.Ranked, 100)]
    public async Task Search_PassagesReplacedAfterTheFundsOwnWereNamed_FindsTheNewOnes(
        SearchMatch match,
        int times
    )
    {
        await SeedReport();
        var swap = new WriteBeforeRead(
            sql => sql.Contains("@@@", StringComparison.Ordinal),
            ReplaceWithCopies,
            times
        );
        await using var context = Fixture.CreateDbContext(builder => builder.AddInterceptors(swap));
        var searcher = HybridChunkSearcherFactory.Bm25Only(
            context,
            fundPassages: Passages(new DocumentFundSectionRepository(context))
        );

        var growth = await searcher.Search(
            "largest holding",
            10,
            Trust,
            match: match,
            fundSeriesId: Growth
        );

        if (times == 1)
            growth.Should().ContainSingle().Which.Content.Should().Be(GrowthHolding.Trim());
        else
        {
            growth.Should().BeEmpty();
            swap.Writes.Should().BeLessThan(times);
        }
    }

    private async Task ReplaceWithCopies()
    {
        await using var writer = Fixture.CreateDbContext();
        await using var transaction = await writer.Database.BeginTransactionAsync();
        var old = await writer.Set<Chunk>().AsNoTracking().ToListAsync();
        await writer.Set<Chunk>().ExecuteDeleteAsync();
        writer.AddRange(
            old.Select(chunk => new Chunk
            {
                DocumentId = chunk.DocumentId,
                Index = chunk.Index,
                StartPosition = chunk.StartPosition,
                EndPosition = chunk.EndPosition,
                StartLineNumber = chunk.StartLineNumber,
                Content = chunk.Content,
                DocumentType = chunk.DocumentType,
                Ticker = chunk.Ticker,
                ReportingDate = chunk.ReportingDate,
            })
        );
        await writer.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task Search_Phrase_LeavesOutAPassageThatHoldsItInTheSiblingsPart()
    {
        await SeedReport();

        var growth = await Search("the management fee is", Growth, SearchMatch.Phrase);

        growth.Select(chunk => chunk.Index).Should().Equal(0, 3);
        (await Search("0.90% of value assets", Growth, SearchMatch.Phrase)).Should().BeEmpty();
        (await Search("0.90% of value assets", Value, SearchMatch.Phrase))
            .Should()
            .ContainSingle()
            .Which.Content.Should()
            .Be(ValueFee.Trim());
    }

    [Fact]
    public async Task Search_NoFund_ReturnsWhatItReturnedBeforeTheFundsWereKnown()
    {
        await SeedReport(withFunds: false);
        var before = await Search("management fee", fundSeriesId: null);
        await AddFunds(await DbContext.Set<Document>().SingleAsync());

        var after = await Search("management fee", fundSeriesId: null);

        before.Select(chunk => chunk.Index).Should().BeEquivalentTo([0, 1, 3]);
        after
            .Select(chunk => (chunk.Id, chunk.Content))
            .Should()
            .Equal(before.Select(chunk => (chunk.Id, chunk.Content)));
    }

    [Fact]
    public async Task Search_FundWithNoKnownPart_ReturnsWhatItsRegistrantsSearchReturns()
    {
        await SeedReport(withFunds: false);

        (await Search("management fee", Growth))
            .Select(chunk => chunk.Id)
            .Should()
            .Equal((await Search("management fee", fundSeriesId: null)).Select(chunk => chunk.Id));
    }

    [Fact]
    public async Task Search_ReportOfOtherFundsOnly_IsLeftOut()
    {
        var issuer = await SeedReport();
        var other = AddDocument(issuer, "The management fee of another fund.\n");
        AddChunk(other, 0, 0, 36);
        DbContext.Add(Declared(other, "S000000003", "Income Fund"));
        await DbContext.SaveChangesAsync();

        (await Search("management fee", Growth))
            .Should()
            .OnlyContain(chunk => chunk.DocumentId != other.Id);
        (await Search("management fee", fundSeriesId: null))
            .Should()
            .Contain(chunk => chunk.DocumentId == other.Id);
    }

    [Fact]
    public async Task FullTextFallbackAndVectorSearch_StayInTheSameScopeAsTheIndex()
    {
        await SeedReport();
        var chunks = await DbContext.Set<Chunk>().OrderBy(chunk => chunk.Index).ToListAsync();
        DbContext.AddRange(
            chunks.Select(chunk => new Embedding
            {
                ChunkId = chunk.Id,
                Model = Model,
                Vector = new Vector(new ReadOnlyMemory<float>([1f, 0f, 0f])),
                VectorDimension = 3,
            })
        );
        await DbContext.SaveChangesAsync();
        var ownIds = await new DocumentFundSectionRepository(DbContext).GetChunkIds(Growth, 10);
        var own = FundPassageScope.Own(Growth, ownIds);
        var rest = FundPassageScope.WithoutSiblings(Growth);

        ownIds.Should().BeEquivalentTo([chunks[0].Id, chunks[1].Id]);
        (await Index(own)).Should().BeEquivalentTo([0, 1]);
        (await Fallback(own)).Should().BeEquivalentTo([0, 1]);
        (await Vectors(own)).Should().BeEquivalentTo([0, 1]);
        (await Index(rest)).Should().BeEquivalentTo([0, 3]);
        (await Fallback(rest)).Should().BeEquivalentTo([0, 3]);
        (await Vectors(rest)).Should().BeEquivalentTo([0, 3]);

        async Task<IEnumerable<int>> Index(FundPassageScope fund) =>
            (
                await new ChunkRepository(DbContext).HybridSearch(fund, "management fee", 10, Trust)
            ).Select(chunk => chunk.Index);

        async Task<IEnumerable<int>> Fallback(FundPassageScope fund) =>
            (
                await new ChunkRepository(DbContext).HybridSearchScopedFallback(
                    fund,
                    "management fee",
                    10,
                    Trust
                )
            ).Select(chunk => chunk.Index);

        async Task<IEnumerable<int>> Vectors(FundPassageScope fund) =>
            (
                await new EmbeddingRepository(DbContext).SearchSimilarChunks(
                    fund,
                    [1f, 0f, 0f],
                    Model,
                    10,
                    Trust
                )
            ).Select(id => chunks.Single(chunk => chunk.Id == id).Index);
    }

    [Fact]
    public async Task SearchDocuments_FundTicker_NamesTheFundOfEachExcerpt()
    {
        await SeedReport();

        var fund = await Tools().SearchDocuments("management fee", "VALUX");
        var market = await Tools().SearchDocuments("management fee");

        fund.Should().Contain("**Excerpt 2 (line ~7) — Value Fund:**").And.Contain("0.90%");
        fund.Should().Contain("**Excerpt 4 (line ~13) — not tied to one fund:**");
        fund.Should().NotContain("Growth Fund").And.NotContain("0.10%").And.NotContain("Alpha");
        market.Should().Contain("**Excerpt 1 (line ~1) — Growth Fund:**");
        market.Should().Contain("**Excerpt 2 (line ~5) — Growth Fund; Value Fund:**");
    }

    [Fact]
    public async Task SearchDocuments_FundSharesATable_PrintsNoRowOfTheSiblingAboveItsExcerpt()
    {
        const string growthRows =
            "| Growth Fund | Shares | Value |\n| --- | --- | --- |\n| Alpha | 10 | 20 |\n";
        const string valueRows = "| Value Fund | | |\n| Beta | 30 | 40 |\n| Gamma | 50 | 60 |\n";
        var issuer = await SeedReport();
        var schedule = AddDocument(issuer, growthRows + valueRows);
        AddChunk(schedule, 0, 0, (growthRows + valueRows).Length);
        DbContext.AddRange(
            Declared(schedule, Growth, "Growth Fund"),
            Declared(schedule, Value, "Value Fund"),
            Section(schedule, Growth, 0, growthRows.Length),
            Section(schedule, Value, growthRows.Length, (growthRows + valueRows).Length)
        );
        await DbContext.SaveChangesAsync();

        var answer = await Tools().SearchDocuments("gamma", "VALUX");

        answer.Should().Contain("| Gamma | 50 | 60 |").And.Contain("— Value Fund:**");
        answer.Should().Contain("belong to another fund's part are left out");
        answer.Should().NotContain("Growth Fund").And.NotContain("Alpha");
    }

    private async Task<List<Chunk>> Search(
        string query,
        string fundSeriesId,
        SearchMatch match = SearchMatch.Ranked
    ) =>
        await HybridChunkSearcherFactory
            .Bm25Only(DbContext, fundPassages: Passages())
            .Search(query, 10, Trust, match: match, fundSeriesId: fundSeriesId);

    private FundPassages Passages(DocumentFundSectionRepository sections = null) =>
        new(
            sections ?? new DocumentFundSectionRepository(DbContext),
            new DocumentRepository(DbContext),
            Files(),
            NullLogger<FundPassages>()
        );

    private RagSearchTools Tools() =>
        new(
            new RagManager(
                HybridChunkSearcherFactory.Bm25Only(DbContext, fundPassages: Passages()),
                new EquityIssuerRepository(DbContext),
                NullLogger<RagManager>(),
                documentRepository: new DocumentRepository(DbContext),
                fileManager: Files(),
                fundPassages: Passages()
            ),
            new SecDocumentService(
                new DocumentRepository(DbContext),
                NullLogger<SecDocumentService>()
            ),
            new EquityIssuerRepository(DbContext),
            new DocumentRepository(DbContext),
            Files(),
            ErrorManager,
            NullLogger<RagSearchTools>(),
            fundSeriesRepository: new FundSeriesRepository(DbContext)
        );

    private static IFileManager Files()
    {
        var files = Substitute.For<IFileManager>();
        files.GetContent(Arg.Any<File>()).Returns(call => call.Arg<File>().FileContent.Bytes);
        return files;
    }

    private async Task<EquityIssuer> SeedReport(bool withFunds = true)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: Trust,
            Name: "Example Trust",
            Cik: "0000012345",
            SecondaryTickers: ["GRWAX", "VALUX"]
        );
        DbContext.Add(issuer);
        DbContext.AddRange(
            Directory(issuer, Growth, "Growth Fund", "GRWAX"),
            Directory(issuer, Value, "Value Fund", "VALUX")
        );
        var document = AddDocument(
            issuer,
            GrowthFee + GrowthHolding + ValueFee + ValueHolding + Notes
        );
        var start = 0;
        var index = 0;
        foreach (var piece in new[] { GrowthFee, GrowthHolding + ValueFee, ValueHolding, Notes })
        {
            AddChunk(document, index++, start, start + piece.Length);
            start += piece.Length;
        }
        await DbContext.SaveChangesAsync();
        if (withFunds)
            await AddFunds(document);
        return issuer;
    }

    private async Task AddFunds(Document document)
    {
        var boundary = (GrowthFee + GrowthHolding).Length;
        DbContext.AddRange(
            Declared(document, Growth, "Growth Fund"),
            Declared(document, Value, "Value Fund"),
            Section(document, Growth, 0, boundary),
            Section(document, Value, boundary, boundary + (ValueFee + ValueHolding).Length)
        );
        await DbContext.SaveChangesAsync();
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

    private static DocumentFundSeries Declared(Document document, string seriesId, string name) =>
        new()
        {
            DocumentId = document.Id,
            SeriesId = seriesId,
            Name = name,
        };

    private static FundSeries Directory(
        EquityIssuer issuer,
        string seriesId,
        string name,
        string ticker
    ) =>
        new()
        {
            IdentityKey = $"cs:{issuer.Id}:{seriesId}",
            Slug = $"fund-{seriesId.ToLowerInvariant()}",
            EquityIssuerId = issuer.Id,
            RegistrantCik = issuer.Cik,
            SeriesId = seriesId,
            SeriesName = name,
            ClassTickers = [ticker],
            LatestNportFilingId = Guid.NewGuid(),
            LatestReportPeriodDate = new DateOnly(2026, 8, 31),
            LatestFilingDate = new DateOnly(2026, 10, 30),
        };

    private Document AddDocument(EquityIssuer issuer, string text)
    {
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes(text) };
        var file = new File
        {
            Name = "report",
            Extension = "txt",
            ContentType = "text/plain",
            Size = content.Bytes.Length,
            FileContent = content,
        };
        content.FileId = file.Id;
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            Issuer = issuer,
            Content = file,
            ContentId = file.Id,
            DocumentType = DocumentType.NCsr,
            ReportingDate = new DateOnly(2026, 11, 6),
            ReportingForDate = new DateOnly(2026, 8, 31),
            LineCount = text.Count(character => character == '\n'),
        };
        DbContext.AddRange(file, document);
        return document;
    }

    private void AddChunk(Document document, int index, int start, int end)
    {
        var text = Encoding.UTF8.GetString(document.Content.FileContent.Bytes);
        DbContext.Add(
            new Chunk
            {
                DocumentId = document.Id,
                Document = document,
                Index = index,
                StartPosition = start,
                EndPosition = end,
                StartLineNumber = text[..start].Count(character => character == '\n') + 1,
                Content = text[start..end].Trim(),
                DocumentType = document.DocumentType,
                Ticker = Trust,
                ReportingDate = document.ReportingDate.ToDateTime(
                    TimeOnly.MinValue,
                    DateTimeKind.Utc
                ),
            }
        );
    }
}
