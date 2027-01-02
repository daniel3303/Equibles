using System.Data.Common;
using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Pgvector;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class ChunkRepositoryRankedScopeTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task ReadVisibility_FiltersBeforePagination_AndLeavesStoredDocumentsAvailable()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "FILR");
        var first = AddDocument(issuer, new DateOnly(2026, 1, 3));
        var hidden = AddDocument(issuer, new DateOnly(2026, 1, 2));
        var last = AddDocument(issuer, new DateOnly(2026, 1, 1));
        await DbContext.SaveChangesAsync();

        var services = new ServiceCollection()
            .AddSingleton<EquiblesFinancialDbContext>(DbContext)
            .AddScoped<IDocumentReadVisibility>(_ => new ExcludeDocument(hidden.Id))
            .AddRepositoriesFrom(typeof(DocumentRepository).Assembly);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var visible = new SecDocumentService(documents, NullLogger<SecDocumentService>());
        var defaultReader = new SecDocumentService(
            new DocumentRepository(DbContext),
            NullLogger<SecDocumentService>()
        );

        (await visible.GetRecentDocuments(maxItems: 1)).Single().Id.Should().Be(first.Id);
        (await visible.GetRecentDocuments(maxItems: 1, page: 2)).Single().Id.Should().Be(last.Id);
        (await defaultReader.GetRecentDocuments(maxItems: 1, page: 2))
            .Single()
            .Id.Should()
            .Be(hidden.Id);
        (await visible.CountDocuments()).Should().Be(2);
        (await documents.GetVisibleWithContent(hidden.Id)).Should().BeNull();
        (await documents.GetVisibleWithContent(hidden.Id, includeFirstSeen: true))
            .Should()
            .BeNull();
        (await documents.GetVisibleWithContent(first.Id)).Id.Should().Be(first.Id);
        (await documents.GetWithContent(hidden.Id)).Id.Should().Be(hidden.Id);
        (await documents.GetPendingChunkDocumentIds(archive: false).ToListAsync())
            .Should()
            .Contain(hidden.Id);
    }

    [Fact]
    public async Task ReadVisibility_UnscopedSearchRefills_AndKeepsTopK()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "FILL");
        var hidden = AddDocument(issuer, new DateOnly(2026, 1, 1));
        for (var index = 0; index < 80; index++)
            AddChunk(hidden, index, "orbital revenue orbital revenue");
        var expected = AddChunk(
            AddDocument(issuer, new DateOnly(2026, 1, 2)),
            0,
            "orbital revenue " + string.Join(' ', Enumerable.Repeat("filler", 200))
        );
        await DbContext.SaveChangesAsync();

        var capture = new RankCapture();
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(capture)
        );
        var chunks = new ChunkRepository(context, new ExcludeDocument(hidden.Id));

        var result = await chunks.HybridSearch("orbital revenue", 1);

        result.Should().ContainSingle().Which.Id.Should().Be(expected.Id);
        capture.Scans.Should().HaveCount(2);
        (await ExplainFirstScan(capture)).Should().Contain("TopKScanExecState");
        (await chunks.HybridSearch("orbital revenue", 1, documentId: hidden.Id)).Should().BeEmpty();
        (await chunks.PhraseSearch("orbital revenue", 1, documentId: hidden.Id)).Should().BeEmpty();
        (await chunks.HybridSearchScopedFallback("orbital revenue", 1, documentId: hidden.Id))
            .Should()
            .BeEmpty();
        (
            await new ChunkRepository(context).HybridSearch(
                "orbital revenue",
                1,
                documentId: hidden.Id
            )
        )
            .Should()
            .ContainSingle()
            .Which.DocumentId.Should()
            .Be(hidden.Id);
    }

    [Fact]
    public async Task ReadVisibility_ExactVectorSearchFiltersBeforeTakingNearest()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "VCTR");
        var hidden = AddDocument(issuer, new DateOnly(2026, 1, 2));
        var visible = AddDocument(issuer, new DateOnly(2026, 1, 1));
        var nearest = AddChunk(hidden, 0, "nearest passage", ticker: "VCTR");
        var second = AddChunk(visible, 0, "second passage", ticker: "VCTR");
        float[] query = [1, 0, 0];
        DbContext.AddRange(
            new Embedding
            {
                Chunk = nearest,
                Model = "test",
                Vector = new Vector(query),
            },
            new Embedding
            {
                Chunk = second,
                Model = "test",
                Vector = new Vector(new float[] { 1, 1, 0 }),
            }
        );
        await DbContext.SaveChangesAsync();

        var embeddings = new EmbeddingRepository(DbContext, new ExcludeDocument(hidden.Id));
        (await embeddings.SearchSimilarChunks(query, "test", 1)).Should().Equal(second.Id);
        (await embeddings.SearchSimilarChunks(query, "test", 1, ticker: "VCTR"))
            .Should()
            .Equal(second.Id);
        (await embeddings.SearchSimilarChunks(query, "test", 1, documentId: hidden.Id))
            .Should()
            .BeEmpty();
        (await new EmbeddingRepository(DbContext).SearchSimilarChunks(query, "test", 1))
            .Should()
            .Equal(nearest.Id);
    }

    [Fact]
    public async Task ReadVisibility_CorrectionBetweenRankingAndValidation_DropsTheNewlyHiddenHit()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "AMND");
        var earliest = new DateOnly(2026, 1, 1);
        var corrected = AddDocument(issuer, earliest);
        AddChunk(corrected, 0, "orbital revenue orbital revenue");
        var expected = AddChunk(AddDocument(issuer, earliest), 0, "orbital revenue");
        await DbContext.SaveChangesAsync();
        var correction = new WriteBeforeRead(
            IsReadByRank,
            async () =>
            {
                await using var writer = Fixture.CreateDbContext();
                await writer
                    .Set<Document>()
                    .Where(document => document.Id == corrected.Id)
                    .ExecuteUpdateAsync(setters =>
                        setters.SetProperty(d => d.ReportingDate, earliest.AddDays(-1))
                    );
            }
        );
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(correction)
        );
        var chunks = new ChunkRepository(context, new FiledSince(earliest));

        (await chunks.HybridSearch("orbital revenue", 1))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(expected.Id);
        correction.Writes.Should().Be(1);
    }

    [Fact]
    public async Task ReadVisibility_FusionRechecksHitsAlreadyLoadedByBm25()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "FUSE");
        var earliest = new DateOnly(2026, 1, 1);
        var corrected = AddDocument(issuer, earliest);
        var keyword = AddChunk(corrected, 0, "orbital revenue orbital revenue");
        var expected = AddChunk(AddDocument(issuer, earliest), 0, "other material");
        float[] query = [1, 0, 0];
        DbContext.Add(
            new Embedding
            {
                Chunk = expected,
                Model = "test",
                Vector = new Vector(query),
            }
        );
        await DbContext.SaveChangesAsync();

        var correction = new WriteBeforeRead(
            sql => sql.Contains("<=>", StringComparison.Ordinal),
            async () =>
            {
                await using var writer = Fixture.CreateDbContext();
                await writer
                    .Set<Document>()
                    .Where(document => document.Id == corrected.Id)
                    .ExecuteUpdateAsync(setters =>
                        setters.SetProperty(d => d.ReportingDate, earliest.AddDays(-1))
                    );
            }
        );
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(correction)
        );
        var visibility = new FiledSince(earliest);
        var embeddings = Substitute.For<IEmbeddingClient>();
        embeddings.IsEnabled.Returns(true);
        embeddings
            .GenerateEmbedding(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(query);
        var chunks = new ChunkRepository(context, visibility);
        var searcher = new HybridChunkSearcher(
            chunks,
            new EmbeddingRepository(context, visibility),
            embeddings,
            Options.Create(new HybridSearchOptions { VectorSource = VectorSource.Table }),
            Options.Create(new EmbeddingConfig { ModelName = "test" }),
            NullLogger<HybridChunkSearcher>(),
            PassageWordCounts.Shipped
        );

        (await searcher.Search("orbital revenue", 2))
            .Should()
            .ContainSingle()
            .Which.Id.Should()
            .Be(expected.Id);
        correction.Writes.Should().Be(1);
        (await searcher.Search("orbital revenue", 2, documentId: keyword.DocumentId))
            .Should()
            .BeEmpty();
    }

    private sealed class ExcludeDocument(Guid id) : IDocumentReadVisibility
    {
        public IQueryable<Document> Apply(IQueryable<Document> documents) =>
            documents.Where(document => document.Id != id);
    }

    private sealed class FiledSince(DateOnly earliest) : IDocumentReadVisibility
    {
        public IQueryable<Document> Apply(IQueryable<Document> documents) =>
            documents.Where(document => document.ReportingDate >= earliest);
    }

    [Fact]
    public async Task Search_NarrowsOutdatedMatchesInsideTheIndex_UsingTheFilingDateRangeAndTopK()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SAME");
        var old = AddDocument(issuer, new DateOnly(2020, 1, 1));
        for (var index = 0; index < 80; index++)
            AddChunk(old, index, "orbital revenue");
        var current = AddDocument(issuer, new DateOnly(2026, 1, 1));
        var expected = AddChunk(
            current,
            0,
            "orbital revenue " + string.Join(' ', Enumerable.Repeat("filler", 200))
        );
        await DbContext.SaveChangesAsync();
        var capture = new RankCapture();
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(capture)
        );

        var result = await new ChunkRepository(context).HybridSearch(
            "orbital revenue",
            1,
            ticker: "SAME",
            startDate: new DateOnly(2025, 1, 1)
        );

        result.Should().ContainSingle().Which.Id.Should().Be(expected.Id);
        capture
            .Scans.Should()
            .ContainSingle("the filing-date range must narrow the index before ranking");
        capture
            .Parameters.Should()
            .Contain(parameter => parameter.Value.ToString().Contains("\"range\""));
        (await ExplainFirstScan(capture)).Should().Contain("TopKScanExecState");
    }

    [Fact]
    public async Task Search_ExcludesForeignFilingsSharingTheSymbol_ByParentOwnership()
    {
        var domestic = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SAME");
        var foreign = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SAME");
        foreign.Presentation.Listing.MarketCountryCode = "PT";
        foreign.Presentation.Listing.MarketIdentifierCode = "XLIS";
        var wrongOwner = AddDocument(foreign, new DateOnly(2026, 1, 1));
        for (var index = 0; index < 80; index++)
            AddChunk(wrongOwner, index, "orbital revenue");
        var expected = AddChunk(
            AddDocument(domestic, new DateOnly(2026, 1, 1)),
            0,
            "orbital revenue " + string.Join(' ', Enumerable.Repeat("filler", 200))
        );
        await DbContext.SaveChangesAsync();

        var result = await new ChunkRepository(DbContext).HybridSearch(
            "orbital revenue",
            1,
            ticker: "SAME",
            startDate: new DateOnly(2025, 1, 1)
        );

        result.Should().ContainSingle().Which.Id.Should().Be(expected.Id);
    }

    [Fact]
    public async Task Search_ReturnsEmptyWithoutScanningTheIndex_WhenTheParentWindowIsEmpty()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "EMPTY");
        var old = AddDocument(issuer, new DateOnly(2020, 1, 1));
        for (var index = 0; index < 80; index++)
            AddChunk(old, index, "orbital revenue");
        await DbContext.SaveChangesAsync();
        var capture = new RankCapture();
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(capture)
        );

        var result = await new ChunkRepository(context).HybridSearch(
            "orbital revenue",
            3,
            startDate: new DateOnly(2025, 1, 1)
        );

        result.Should().BeEmpty();
        capture.Scans.Should().BeEmpty();
    }

    [Fact]
    public async Task Search_LargeDateWindowRanksOnce_WithTheRangeInsideTheIndex()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "LARGE");
        var old = AddDocument(issuer, new DateOnly(2020, 1, 1));
        for (var index = 0; index < 80; index++)
            AddChunk(old, index, "orbital revenue");
        for (var index = 0; index < 4097; index++)
            AddDocument(issuer, new DateOnly(2026, 1, 1));
        var expected = AddChunk(
            AddDocument(issuer, new DateOnly(2026, 1, 1)),
            0,
            "orbital revenue " + string.Join(' ', Enumerable.Repeat("filler", 200))
        );
        await DbContext.SaveChangesAsync();
        var capture = new RankCapture();
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(capture)
        );

        var result = await new ChunkRepository(context).HybridSearch(
            "orbital revenue",
            1,
            startDate: new DateOnly(2025, 1, 1)
        );

        result.Should().ContainSingle().Which.Id.Should().Be(expected.Id);
        capture.Scans.Should().ContainSingle("a wide window is a range, not a document list");
        capture
            .Parameters.Should()
            .Contain(parameter => parameter.Value.ToString().Contains("\"range\""))
            .And.NotContain(parameter => parameter.Value.ToString().Contains("term_set"));
        (await ExplainFirstScan(capture)).Should().Contain("TopKScanExecState");
    }

    [Fact]
    public async Task Search_EndDateIncludesItsWholeDay_AndExcludesTheNextDay()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "EDGE");
        var lastDay = AddChunk(AddDocument(issuer, new DateOnly(2026, 2, 1)), 0, "orbital revenue");
        AddChunk(AddDocument(issuer, new DateOnly(2026, 2, 2)), 0, "orbital revenue");
        var firstDay = AddChunk(
            AddDocument(issuer, new DateOnly(2026, 1, 1)),
            0,
            "orbital revenue"
        );
        AddChunk(AddDocument(issuer, new DateOnly(2025, 12, 31)), 0, "orbital revenue");
        await DbContext.SaveChangesAsync();

        var result = await new ChunkRepository(DbContext).HybridSearch(
            "orbital revenue",
            10,
            startDate: new DateOnly(2026, 1, 1),
            endDate: new DateOnly(2026, 2, 1)
        );

        result.Select(chunk => chunk.Id).Should().BeEquivalentTo([lastDay.Id, firstDay.Id]);
    }

    // ParadeDB 0.24 (production) matches nothing for a bound outside its nanosecond timestamp
    // span, while later versions clamp it, so the bound must leave the query open.
    [Theory]
    [InlineData("2026-01-01", "9999-12-31", "2026-01-01T00:00:00Z", "9999")]
    [InlineData("0500-01-01", "2026-02-01", "2026-02-01T00:00:00Z", "0500")]
    [InlineData("2026-01-01", "2262-04-12", "2026-01-01T00:00:00Z", "2262")]
    public async Task Search_BoundOutsideTheIndexedSpan_StaysOpen(
        string start,
        string end,
        string keptBound,
        string droppedBound
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "OPEN");
        var hit = AddChunk(AddDocument(issuer, new DateOnly(2026, 2, 1)), 0, "orbital revenue");
        await DbContext.SaveChangesAsync();
        var capture = new RankCapture();
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(capture)
        );

        var result = await new ChunkRepository(context).HybridSearch(
            "orbital revenue",
            10,
            startDate: DateOnly.Parse(start, CultureInfo.InvariantCulture),
            endDate: DateOnly.Parse(end, CultureInfo.InvariantCulture)
        );

        result.Select(chunk => chunk.Id).Should().Equal(hit.Id);
        capture
            .Parameters.Select(parameter => parameter.Value.ToString())
            .Where(value => value.Contains("\"range\""))
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(value => value.Contains(keptBound) && !value.Contains(droppedBound));
    }

    // The window reaches ParadeDB as text; a culture-formatted time ("00.00.00") is rejected and
    // a Buddhist-calendar year matches nothing.
    [Theory]
    [InlineData("fi-FI")]
    [InlineData("th-TH")]
    public async Task Search_DateWindow_IsCultureInvariant(string culture)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "LOCALE");
        var hit = AddChunk(AddDocument(issuer, new DateOnly(2026, 2, 1)), 0, "orbital revenue");
        AddChunk(AddDocument(issuer, new DateOnly(2025, 12, 31)), 0, "orbital revenue");
        await DbContext.SaveChangesAsync();
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try
        {
            var result = await new ChunkRepository(DbContext).HybridSearch(
                "orbital revenue",
                10,
                startDate: new DateOnly(2026, 1, 1),
                endDate: new DateOnly(2026, 2, 1)
            );

            result.Select(chunk => chunk.Id).Should().Equal(hit.Id);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public async Task Search_RanksTextAcrossDocumentTypes_WithoutBoostingRareTypes()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "RANK");
        var annual = AddDocument(issuer, new DateOnly(2026, 1, 1));
        var expected = AddChunk(annual, 0, "orbital revenue", DateTime.UtcNow);
        for (var index = 1; index <= 40; index++)
            AddChunk(annual, index, "unrelated filing text", DateTime.UtcNow);
        var quarterly = AddDocument(issuer, new DateOnly(2026, 1, 1));
        quarterly.DocumentType = DocumentType.TenQ;
        AddChunk(
            quarterly,
            0,
            "orbital revenue " + string.Join(' ', Enumerable.Repeat("filler", 4)),
            DateTime.UtcNow
        );
        await DbContext.SaveChangesAsync();

        var result = await new ChunkRepository(DbContext).HybridSearch(
            "orbital revenue",
            1,
            documentTypes: [DocumentType.TenK, DocumentType.TenQ]
        );

        result.Should().ContainSingle().Which.Id.Should().Be(expected.Id);
    }

    [Fact]
    public async Task Search_DateWindowFollowsTheParentDate_WhenAWriterPassesAStaleChunkDate()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "DATES");
        var tooNew = AddDocument(issuer, new DateOnly(2026, 3, 1));
        AddChunk(tooNew, 0, "orbital revenue", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var wrongType = AddDocument(issuer, new DateOnly(2026, 1, 1));
        wrongType.DocumentType = DocumentType.TenQ;
        AddChunk(
            wrongType,
            0,
            "orbital revenue",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        );
        var expected = AddChunk(
            AddDocument(issuer, new DateOnly(2026, 1, 1)),
            0,
            "orbital revenue",
            new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        );
        await DbContext.SaveChangesAsync();

        var result = await new ChunkRepository(DbContext).HybridSearch(
            "orbital revenue",
            3,
            documentTypes: [DocumentType.TenK],
            startDate: new DateOnly(2026, 1, 1),
            endDate: new DateOnly(2026, 2, 1)
        );

        result.Should().ContainSingle().Which.Id.Should().Be(expected.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_PreservesCallerCancellationAndRestoresTimeout(bool callerCancels)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SLOW");
        AddChunk(
            AddDocument(issuer, new DateOnly(2026, 1, 1)),
            0,
            "orbital revenue",
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        );
        await DbContext.SaveChangesAsync();
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(new RankCapture(delay: true))
        );
        var originalTimeout = context.Database.GetCommandTimeout();
        using var cancellation = new CancellationTokenSource();
        if (callerCancels)
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
        Func<Task> search = () =>
            new ChunkRepository(context).HybridSearch(
                "orbital revenue",
                1,
                ticker: "SLOW",
                commandTimeoutSeconds: 1,
                cancellationToken: cancellation.Token
            );

        if (callerCancels)
            await search.Should().ThrowAsync<OperationCanceledException>();
        else
            await search.Should().ThrowAsync<ChunkSearchTimeoutException>();
        context.Database.GetCommandTimeout().Should().Be(originalTimeout);
        context.Database.CurrentTransaction.Should().BeNull();
    }

    // Rounds of 64 then 128 candidates find one in-scope match among 200 foreign ones, so the
    // ceiling throw must carry that validated match rather than discard it.
    [Fact]
    public async Task Search_CandidateCeilingExhausted_CarriesTheValidatedMatches()
    {
        var expected = SeedOneDomesticMatchAmongForeignOnes("CEIL", 200);
        await DbContext.SaveChangesAsync();

        Func<Task> search = () =>
            new ChunkRepository(DbContext, maximumCandidateCount: 128).HybridSearch(
                "orbital revenue",
                2,
                ticker: "CEIL"
            );

        var timeout = (await search.Should().ThrowAsync<ChunkSearchTimeoutException>()).Which;
        timeout.PartialResults.Select(chunk => chunk.Id).Should().Equal(expected.Id);
    }

    // The statement budget runs out during the second ranked round; the first round's validated
    // match survives the timeout.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_BudgetSpentInALaterRound_CarriesTheEarlierRoundsMatches(
        bool useVisibility
    )
    {
        var expected = SeedOneDomesticMatchAmongForeignOnes("LATE", 100);
        await DbContext.SaveChangesAsync();
        var capture = new RankCapture(delay: true, firstDelayedScan: 1);
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(capture)
        );

        var hiddenId = await context
            .Set<Document>()
            .Where(document => document.Id != expected.DocumentId)
            .Select(document => document.Id)
            .SingleAsync();
        var chunks = useVisibility
            ? new ChunkRepository(context, new ExcludeDocument(hiddenId))
            : new ChunkRepository(context);
        Func<Task> search = () =>
            chunks.HybridSearch(
                "orbital revenue",
                2,
                ticker: useVisibility ? null : "LATE",
                commandTimeoutSeconds: 3
            );

        var timeout = (await search.Should().ThrowAsync<ChunkSearchTimeoutException>()).Which;
        capture.Scans.Should().HaveCount(2);
        timeout.PartialResults.Select(chunk => chunk.Id).Should().Equal(expected.Id);
    }

    // Another session replaces the filing's passages once the index has ranked the old ones and
    // before they are read, so neither the old ids nor the new passages are in that round.
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task Search_PassagesReplacedBetweenRankingAndReading_ReturnsTheNewOnes(
        int maxResults,
        bool useVisibility
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "SWAP");
        var replaced = AddDocument(issuer, new DateOnly(2026, 1, 1));
        AddChunk(replaced, 0, "orbital revenue orbital revenue", ticker: "SWAP");
        var other = AddChunk(
            AddDocument(issuer, new DateOnly(2026, 1, 1)),
            0,
            "orbital revenue " + string.Join(' ', Enumerable.Repeat("filler", 200)),
            ticker: "SWAP"
        );
        await DbContext.SaveChangesAsync();
        var swap = new WriteBeforeRead(IsReadByRank, () => ReplacePassage(replaced.Id));
        var capture = new RankCapture();
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(capture, swap)
        );

        var chunks = useVisibility
            ? new ChunkRepository(context, new FiledSince(new DateOnly(2026, 1, 1)))
            : new ChunkRepository(context);
        var result = await chunks.HybridSearch(
            "orbital revenue",
            maxResults,
            ticker: useVisibility ? null : "SWAP"
        );

        swap.Writes.Should().Be(1);
        result[0].DocumentId.Should().Be(replaced.Id);
        result[0].Content.Should().EndWith("anew");
        result.Skip(1).Select(chunk => chunk.Id).Should().Equal(maxResults == 1 ? [] : [other.Id]);
        capture.Scans.Should().HaveCount(2);
    }

    [Fact]
    public async Task Search_PassagesReplacedInEveryRound_StopsRankingAgain()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "BUSY");
        var replaced = AddDocument(issuer, new DateOnly(2026, 1, 1));
        AddChunk(replaced, 0, "orbital revenue orbital revenue", ticker: "BUSY");
        var other = AddChunk(
            AddDocument(issuer, new DateOnly(2026, 1, 1)),
            0,
            "orbital revenue",
            ticker: "BUSY"
        );
        await DbContext.SaveChangesAsync();
        var swap = new WriteBeforeRead(IsReadByRank, () => ReplacePassage(replaced.Id), 100);
        var capture = new RankCapture();
        await using var context = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(capture, swap)
        );

        var result = await new ChunkRepository(context).HybridSearch(
            "orbital revenue",
            5,
            ticker: "BUSY"
        );

        result.Select(chunk => chunk.Id).Should().Equal(other.Id);
        capture.Scans.Should().HaveCount(3);
    }

    // The statement that reads the ranked passages whole, unlike the ranking and any check of ids.
    private static bool IsReadByRank(string sql) =>
        sql.Contains("\"Content\"", StringComparison.Ordinal)
        && !sql.Contains("@@@", StringComparison.Ordinal);

    private async Task ReplacePassage(Guid documentId)
    {
        await using var writer = Fixture.CreateDbContext();
        await using var transaction = await writer.Database.BeginTransactionAsync();
        var chunks = writer.Set<Chunk>().Where(chunk => chunk.DocumentId == documentId);
        var old = await chunks.AsNoTracking().SingleAsync();
        await chunks.ExecuteDeleteAsync();
        writer.Add(
            new Chunk
            {
                DocumentId = documentId,
                Index = 0,
                Content = "orbital revenue orbital revenue anew",
                Ticker = old.Ticker,
                DocumentType = old.DocumentType,
                ReportingDate = old.ReportingDate,
            }
        );
        await writer.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    // The domestic chunk outranks the foreign ones (higher term frequency, shorter text), and the
    // foreign issuer shares the symbol so only parent validation can drop its chunks.
    private Chunk SeedOneDomesticMatchAmongForeignOnes(string ticker, int foreignCount)
    {
        var domestic = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: ticker);
        var foreign = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: ticker);
        foreign.Presentation.Listing.MarketCountryCode = "PT";
        foreign.Presentation.Listing.MarketIdentifierCode = "XLIS";
        var wrongOwner = AddDocument(foreign, new DateOnly(2026, 1, 1));
        for (var index = 0; index < foreignCount; index++)
            AddChunk(
                wrongOwner,
                index,
                "orbital revenue " + string.Join(' ', Enumerable.Repeat("filler", 50)),
                ticker: ticker
            );
        return AddChunk(
            AddDocument(domestic, new DateOnly(2026, 1, 1)),
            0,
            "orbital revenue orbital revenue",
            ticker: ticker
        );
    }

    private Document AddDocument(EquityIssuer issuer, DateOnly date)
    {
        var document = new Document
        {
            Issuer = issuer,
            DocumentType = DocumentType.TenK,
            ReportingDate = date,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
                Size = 1,
                FileContent = new FileContent { Bytes = [1] },
            },
        };
        DbContext.Add(document);
        return document;
    }

    // writerDate stands in for a writer that passes a date other than the parent's; the chunk
    // trigger replaces it, so every seeded chunk carries its document's filing date.
    private Chunk AddChunk(
        Document document,
        int index,
        string content,
        DateTime? writerDate = null,
        string ticker = "SAME"
    )
    {
        var chunk = new Chunk
        {
            Document = document,
            Index = index,
            Content = content,
            Ticker = ticker,
            DocumentType = document.DocumentType,
            ReportingDate =
                writerDate
                ?? DateTime.SpecifyKind(
                    document.ReportingDate.ToDateTime(TimeOnly.MinValue),
                    DateTimeKind.Utc
                ),
        };
        DbContext.Add(chunk);
        return chunk;
    }

    private async Task<string> ExplainFirstScan(RankCapture capture)
    {
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN " + capture.Scans[0];
        foreach (var parameter in capture.Parameters)
            command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync();
        var plan = new List<string>();
        while (await reader.ReadAsync())
            plan.Add(reader.GetString(0));
        return string.Join('\n', plan);
    }

    // firstDelayedScan holds back the BM25 scans from that zero-based position on.
    private sealed class RankCapture(bool delay = false, int firstDelayedScan = 0)
        : DbCommandInterceptor
    {
        public List<string> Scans { get; } = [];
        public List<NpgsqlParameter> Parameters { get; } = [];

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("@@@", StringComparison.Ordinal))
            {
                if (Scans.Count == 0)
                    foreach (NpgsqlParameter parameter in command.Parameters)
                        Parameters.Add(
                            new NpgsqlParameter(parameter.ParameterName, parameter.NpgsqlDbType)
                            {
                                Value = parameter.Value,
                            }
                        );
                Scans.Add(command.CommandText);
                if (delay && Scans.Count > firstDelayedScan)
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }
}
