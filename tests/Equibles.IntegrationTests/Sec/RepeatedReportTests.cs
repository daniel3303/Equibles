using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Repositories;
using Equibles.Messaging.Contracts.Sec;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A register and the public index each hold the same European annual report, and a register holds it again
/// after every change of its catalogue row. The copies are one report; a corrected one is another.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public partial class RepeatedReportTests : ParadeDbMcpTestBase
{
    private const string Text = "Annual report\nRevenue 1,250\nEquity 830\n";

    // The same lines and the same length, one other digit.
    private const string Corrected = "Annual report\nRevenue 1,270\nEquity 830\n";

    private static readonly DateOnly Period = new(2025, 12, 31);
    private static readonly DateOnly First = new(2026, 3, 5);
    private static readonly DateOnly Later = new(2026, 3, 10);

    private EquityIssuer _company;

    public RepeatedReportTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(5, 5, false)]
    [InlineData(6, 9, false)]
    [InlineData(6, 6, true)]
    [InlineData(0, 0, false, true)]
    [InlineData(1, 1, true, true)]
    [InlineData(1, 2, false, true)]
    public async Task Mark_EqualTextRequiresOneReadableVersion(
        int one,
        int two,
        bool linked,
        bool json = false
    )
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var second = await Save(Text, Later);
        await DbContext.Set<RepeatedReport>().ExecuteDeleteAsync();
        await SetDocument(
            first,
            set =>
                set.SetProperty(d => d.NormalizedContentVersion, one)
                    .SetProperty(d => d.XbrlType, json ? XbrlType.JsonXbrl : XbrlType.InlineIxbrl)
        );
        await SetDocument(
            second,
            set =>
                set.SetProperty(d => d.NormalizedContentVersion, two)
                    .SetProperty(d => d.XbrlType, json ? XbrlType.JsonXbrl : XbrlType.InlineIxbrl)
        );

        await Mark();

        (await Marks()).Should().HaveCount(linked ? 1 : 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lists_ManyNewerCopies_ApplyTheLimitToStandingDocuments(bool tab)
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var corrected = await Save(Corrected, First.AddDays(-1));
        var content = await DbContext
            .Set<Document>()
            .Where(d => d.Id == first)
            .Select(d => d.ContentId)
            .SingleAsync();
        for (var index = 0; index < 101; index++)
        {
            var copy = new Document
            {
                EquityIssuerId = _company.Id,
                ReportingDate = Later,
                ReportingForDate = Period,
                DocumentType = DocumentType.EsefAnnualReport,
                ContentId = content,
            };
            DbContext.Add(copy);
            DbContext.Add(new RepeatedReport { DocumentId = copy.Id, StandingDocumentId = first });
        }
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var repository = new DocumentRepository(DbContext);
        if (tab)
        {
            Equibles.Web.Services.StockTabService Tabs(
                IOptions<RepeatedReportOptions> options = null
            ) =>
                new(
                    null,
                    null,
                    null,
                    null,
                    null,
                    repository,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    repeatedReports: options
                );
            (await Tabs().LoadDocumentsTab(_company))
                .Documents.Should()
                .OnlyContain(d => d.ReportingDate == Later);
            var tabs = Tabs(Once());
            (await tabs.LoadDocumentsTab(_company))
                .Documents.Select(d => d.Id)
                .Should()
                .Equal(first, corrected);
        }
        else
        {
            var searcher = HybridChunkSearcherFactory.Bm25Only(DbContext);
            var provider = new SecDocumentSearchProvider(searcher, repository, Once());
            var request = new Equibles.Search.Abstractions.SearchRequest
            {
                Query = "ADYEY",
                MaxPerProvider = 2,
            };
            (
                await new SecDocumentSearchProvider(searcher, repository).Search(
                    request,
                    CancellationToken.None
                )
            )
                .Hits.Should()
                .HaveCount(2)
                .And.OnlyContain(hit => hit.Date == Later);
            (await provider.Search(request, CancellationToken.None))
                .Hits.Select(hit => hit.RouteValues["id"])
                .Should()
                .Equal(first.ToString(), corrected.ToString());
            var window = new Equibles.Search.Abstractions.SearchRequest
            {
                Query = "ADYEY",
                MaxPerProvider = 2,
                DateFrom = Later,
            };
            (await provider.Search(window, CancellationToken.None)).Hits.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_PendingComparison_PublishesOnlyTheCommittedMarkedCopy(bool rollback)
    {
        await SeedCompany();
        var standing = await Save(Text, First);
        var bus = Substitute.For<IBus>();
        var reader = Substitute.For<IFileManager>();
        Guid? inserted = null;
        Guid? published = null;
        async Task<Stream> InspectInsert(Equibles.Media.Data.Models.File file)
        {
            // The writer is between its insert and the duplicate decision. A separate
            // connection must not be able to pick the new document up for chunking.
            inserted = await DbContext
                .Set<Document>()
                .Where(d => d.Id != standing)
                .Select(d => d.Id)
                .SingleAsync();
            (await DbContext.Set<RepeatedReport>().AnyAsync()).Should().BeFalse();
            await using var observer = Fixture.CreateDbContext();
            (await observer.Set<Document>().Select(d => d.Id).SingleAsync()).Should().Be(standing);
            if (rollback)
                throw new InvalidOperationException("Abort comparison");
            return await Files().OpenRead(file);
        }

        async Task InspectPublication(DocumentSaved message)
        {
            await using var observer = Fixture.CreateDbContext();
            (
                await observer
                    .Set<Document>()
                    .AnyAsync(d =>
                        d.Id == message.DocumentId
                        && observer
                            .Set<RepeatedReport>()
                            .Any(m => m.DocumentId == d.Id && m.StandingDocumentId == standing)
                    )
            )
                .Should()
                .BeTrue();
            published = message.DocumentId;
        }

        reader
            .OpenRead(Arg.Any<Equibles.Media.Data.Models.File>())
            .Returns(call => InspectInsert(call.Arg<Equibles.Media.Data.Models.File>()));
        bus.Publish(Arg.Any<DocumentSaved>(), Arg.Any<CancellationToken>())
            .Returns(call => InspectPublication(call.Arg<DocumentSaved>()));
        var save = () =>
            Persistence(bus, reader)
                .Save(
                    _company,
                    Encoding.UTF8.GetBytes(Text),
                    "report.txt",
                    DocumentType.EsefAnnualReport,
                    Later,
                    Period,
                    "https://example.test/report",
                    Guid.NewGuid().ToString("N")
                );

        if (rollback)
        {
            await save.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("Abort comparison");
            await bus.DidNotReceive()
                .Publish(Arg.Any<DocumentSaved>(), Arg.Any<CancellationToken>());
            await using var observer = Fixture.CreateDbContext();
            (await observer.Set<Document>().Select(d => d.Id).SingleAsync()).Should().Be(standing);
            (await Marks()).Should().BeEmpty();
        }
        else
        {
            await save();
            published.Should().Be(inserted);
            (await Marks()).Should().BeEquivalentTo([(inserted.Value, standing)]);
        }
        inserted.Should().NotBeNull();
    }

    [Fact]
    public async Task Save_EarlierCopyArrivesLater_StandsForTheReport()
    {
        await SeedCompany();
        var later = await Save(Text, Later);
        var first = await Save(Text, First);
        var last = await Save(Text, Later.AddDays(30));

        (await Marks()).Should().BeEquivalentTo([(later, first), (last, first)]);
    }

    [Fact]
    public async Task Save_CorrectionOfOneDigit_StaysItsOwnReport()
    {
        await SeedCompany();
        await Save(Text, First);
        await Save(Corrected, Later);

        (await Marks()).Should().BeEmpty();
    }

    // Nine stored reports have no text; that they share it says nothing. Neither does white space,
    // of any kind or length: two reports whose pages gave no words are not known to be one.
    [Theory]
    [InlineData("", 1)]
    [InlineData("\n", 1)]
    [InlineData(" \t\r\n\n", 1)]
    [InlineData("\u00a0\u2003\u3000\n", 1)]
    [InlineData("\u3000", 100_000)]
    public async Task Save_TextsWithoutAWord_AreNeverOneReport(string blank, int times)
    {
        var text = string.Concat(Enumerable.Repeat(blank, times));
        await SeedCompany();
        await Save(text, First);
        await Save(text, Later);
        await Mark();

        (await Marks()).Should().BeEmpty();
        (await Listed()).Should().HaveCount(2);
    }

    [Fact]
    public async Task Save_WordsAfterLongWhiteSpace_StillProveOneReport()
    {
        var space = new string('\u3000', 100_000);
        await SeedCompany();
        var first = await Save(space + Text, First);
        var copy = await Save(space + Text, Later);
        await Save(space + Corrected, Later.AddDays(1));

        (await Marks()).Should().BeEquivalentTo([(copy, first)]);
    }

    [Fact]
    public async Task Mark_CopyWhoseOriginalCanBeShown_StandsBeforeAnEarlierOne()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var withPage = await Save(Text, Later);
        await SetDocument(
            withPage,
            set =>
                set.SetProperty(d => d.XbrlStatus, XbrlCaptureStatus.Captured)
                    .SetProperty(d => d.XbrlType, XbrlType.InlineIxbrl)
        );

        await Mark();

        (await Marks()).Should().BeEquivalentTo([(first, withPage)]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ReplaceContent_AtTheProofVersion_RetainsThePairWithoutProvingAnotherLink(
        bool rewriteStanding,
        bool digit
    )
    {
        await SeedCompany();
        var standing = await Save(Text, First);
        var copy = await Save(Text, Later);
        var proof = (
            await DbContext.Set<RepeatedReport>().AsNoTracking().SingleAsync()
        ).ContentVersion;
        var changed = digit ? Corrected : Text + "Additional text from an image";
        await Replace(rewriteStanding ? standing : copy, changed);
        await Mark();
        var mark = await DbContext.Set<RepeatedReport>().AsNoTracking().SingleAsync();
        mark.DocumentId.Should().Be(copy);
        mark.StandingDocumentId.Should().Be(standing);
        mark.ContentVersion.Should().Be(proof);

        var unrelated = await Save(rewriteStanding ? Text : changed, Later.AddDays(1));
        await Mark();
        (await Marks()).Should().BeEquivalentTo([(copy, standing)]);
        (await Listed()).Should().BeEquivalentTo([standing, unrelated]);
    }

    [Theory]
    [InlineData(SearchMatch.Ranked)]
    [InlineData(SearchMatch.Phrase)]
    public async Task Searches_MarketWideRetainsOnlyTheStrongerEnrichedSource(SearchMatch match)
    {
        await SeedCompany();
        var standing = await Save(Text, First);
        var copy = await Save(Text, Later);
        const string query = "liquidity reserve";
        const string enrichment =
            "liquidity reserve liquidity reserve liquidity reserve supplemental disclosure";
        await Replace(copy, Text + enrichment);
        AddChunk(
            standing,
            First,
            query + " " + string.Concat(Enumerable.Repeat("annual financing ", 40))
        );
        AddChunk(copy, Later, enrichment);
        await DbContext.SaveChangesAsync();
        var chunks = new ChunkRepository(DbContext, Once());
        var searcher = new HybridChunkSearcher(
            chunks,
            new EmbeddingRepository(DbContext, Once()),
            null,
            Options.Create(new HybridSearchOptions { Enabled = false }),
            Options.Create(new EmbeddingConfig()),
            NullLogger<HybridChunkSearcher>()
        );

        var hits = await searcher.Search(query, 10, match: match);
        var winner = hits.Should().ContainSingle().Which;
        winner.DocumentId.Should().Be(copy);
        winner.Content.Should().Be(enrichment);
        winner.ReportingDate.Should().Be(Later.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        (await searcher.Search("supplemental disclosure", 10, match: match))
            .Single()
            .DocumentId.Should()
            .Be(copy);
        (await searcher.Search(query, 10, endDate: First, match: match))
            .Single()
            .DocumentId.Should()
            .Be(standing);
        (await searcher.Search(query, 10, startDate: Later, match: match))
            .Single()
            .DocumentId.Should()
            .Be(copy);
        (await searcher.Search(query, 10, documentId: copy, match: match))
            .Single()
            .DocumentId.Should()
            .Be(copy);
        (await searcher.Search(query, 10, ticker: "ADYEY", match: match))
            .Single()
            .DocumentId.Should()
            .Be(standing);
        (await HybridChunkSearcherFactory.Bm25Only(DbContext).Search(query, 10, match: match))
            .Should()
            .HaveCount(2);
    }

    // The second look for a fund can include ordinary filings with no declared series.
    // Even without a ticker, that look remains scoped to the fund.
    [Theory]
    [InlineData(SearchMatch.Ranked)]
    [InlineData(SearchMatch.Phrase)]
    public async Task Searches_FundScopeKeepsItsOwnSelectionWithListOnceEnabled(SearchMatch match)
    {
        await SeedCompany();
        var standing = await Save(Text, First);
        var copy = await Save(Text, Later);
        await Replace(copy, Text + "Additional disclosure");
        AddChunk(standing, First, Text);
        AddChunk(copy, Later, Text + "Additional disclosure");
        await DbContext.SaveChangesAsync();

        var searcher = new HybridChunkSearcher(
            new ChunkRepository(DbContext, Once()),
            new EmbeddingRepository(DbContext, Once()),
            null,
            Options.Create(new HybridSearchOptions { Enabled = false }),
            Options.Create(new EmbeddingConfig()),
            NullLogger<HybridChunkSearcher>(),
            fundPassages: new FundPassages(
                new DocumentFundSectionRepository(DbContext),
                new DocumentRepository(DbContext),
                Substitute.For<IFileManager>(),
                NullLogger<FundPassages>()
            )
        );
        foreach (var ticker in new[] { null, "ADYEY" })
        {
            var hits = await searcher.Search(
                "annual report",
                10,
                ticker,
                match: match,
                fundSeriesId: "S000000001"
            );
            hits.Select(hit => hit.DocumentId).Should().BeEquivalentTo([standing, copy]);
        }
    }

    // Image and table readers rewrite one document at a time.
    [Fact]
    public async Task ReplaceContent_OfOneCopy_KeepsTheMark()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var later = await Save(Text, Later);

        await Replace(first, Text + "Text read from a picture\n");

        (await Marks()).Should().BeEquivalentTo([(later, first)]);
    }

    // The chunk replay marks the document after this writer loaded it, so only the row knows of it.
    [Fact]
    public async Task ReplaceContent_OfACopyWhoseReplacedPassagesAwaitEmbeddings_KeepsTheLinkAndEndsTheWait()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var later = await Save(Text, Later);
        AddChunk(first, First, Text);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var document = await new DocumentRepository(DbContext).GetWithContent(first);
        await SetReplayed(first);

        await Persistence().ReplaceContent(document, Encoding.UTF8.GetBytes(Text + "More\n"));

        var stored = await Stored(first);
        stored.ChunkReplayAwaitingEmbeddingAt.Should().BeNull();
        stored.ChunkedAt.Should().BeNull();
        (await DbContext.Set<Chunk>().AnyAsync(chunk => chunk.DocumentId == first))
            .Should()
            .BeFalse();
        (await Marks()).Should().BeEquivalentTo([(later, first)]);
    }

    // As the chunk replay leaves a document whose passages it replaced.
    private Task SetReplayed(Guid documentId) =>
        SetDocument(
            documentId,
            set =>
                set.SetProperty(d => d.ChunkedAt, DateTime.UtcNow)
                    .SetProperty(d => d.ChunkerVersion, Document.CurrentChunkerVersion)
                    .SetProperty(d => d.ChunkReplayAwaitingEmbeddingAt, DateTime.UtcNow)
        );

    [Fact]
    public async Task ReplaceContent_BothTextsWrittenByANewerConverterAndDifferent_SeparatesTheReports()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var later = await Save(Text, Later);
        await SetDocument(
            first,
            set =>
                set.SetProperty(
                    d => d.NormalizedContentVersion,
                    d => d.NormalizedContentVersion + 1
                )
        );
        await SetDocument(
            later,
            set =>
                set.SetProperty(
                    d => d.NormalizedContentVersion,
                    d => d.NormalizedContentVersion + 1
                )
        );

        await Replace(later, Corrected);

        (await Marks()).Should().BeEmpty();
    }

    // Two converter changes close together: the texts differ because their versions do.
    [Fact]
    public async Task ReplaceContent_TextsOfTwoNewerConvertersDiffer_KeepsTheMark()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var later = await Save(Text, Later);
        await SetDocument(
            first,
            set =>
                set.SetProperty(
                    d => d.NormalizedContentVersion,
                    d => d.NormalizedContentVersion + 1
                )
        );
        await SetDocument(
            later,
            set =>
                set.SetProperty(
                    d => d.NormalizedContentVersion,
                    d => d.NormalizedContentVersion + 2
                )
        );

        await Replace(later, Corrected);

        (await Marks()).Should().BeEquivalentTo([(later, first)]);
    }

    [Fact]
    public async Task Mark_SameLinesWrittenByAnEarlierConverter_SendsOnlyTheOlderTextToTheRebuild()
    {
        await SeedCompany();
        var older = await Save("Annual  report\nRevenue 1,250\nEquity 830\n", First);
        await Save(Text, Later);
        var envelope = await DbContext
            .Set<Document>()
            .Where(d => d.Id == older)
            .Select(d => d.ContentId)
            .SingleAsync();
        await SetDocument(
            older,
            set =>
                set.SetProperty(d => d.NormalizedContentVersion, 6)
                    .SetProperty(d => d.NormalizedContentAttempts, 2)
                    .SetProperty(d => d.XbrlStatus, XbrlCaptureStatus.Captured)
                    .SetProperty(d => d.XbrlType, XbrlType.InlineIxbrl)
                    .SetProperty(d => d.XbrlContentId, envelope)
        );

        var result = await Mark();

        (await DbContext.Set<Document>().SingleAsync(d => d.Id == older))
            .NormalizedContentVersion.Should()
            .Be(6);
        result.Rebuilds.Single().Attempts.Should().Be(2);
        result.Rebuilds.Select(copy => copy.DocumentId).Should().Equal(older);
        result.LeftApart.Should().Be(2);
        (await new DocumentRepository(DbContext).GetPendingNormalizedContent().ToListAsync())
            .Select(d => d.Id)
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pass_MarkedCopyLosesPeriodOrLeavesForm_ListsBothDocuments(bool losesPeriod)
    {
        await SeedCompany();
        var standing = await Save(Text, First);
        var copy = await Save(Text, Later);
        (await Marks()).Should().BeEquivalentTo([(copy, standing)]);

        if (losesPeriod)
            await SetDocument(
                copy,
                set => set.SetProperty(d => d.ReportingForDate, DateOnly.MinValue)
            );
        else
            await SetDocument(
                copy,
                set => set.SetProperty(d => d.DocumentType, DocumentType.FormD)
            );

        await Pass();

        (await Listed()).Should().BeEquivalentTo([copy, standing]);
    }

    [Fact]
    public async Task Pass_ListOnceAlone_ClearsInvalidLinksWithoutComparingOrRebuilding()
    {
        await SeedCompany();
        var standing = await Save(Text, First);
        var copy = await Save(Text, Later);
        var chain = await Save(Text, Later.AddDays(1));
        var self = await Save(Corrected, Later);
        var wrongPeriod = await Save(Text, Later, Period.AddYears(-1));
        var wrongForm = await Save(Text, Later, form: DocumentType.EsefReport);
        var wrongIssuer = await Save(Text, Later.AddDays(2));
        var other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAA",
            Name: "Other issuer"
        );
        DbContext.Add(other);
        DbContext.AddRange(
            new RepeatedReport { DocumentId = self, StandingDocumentId = self },
            new RepeatedReport { DocumentId = wrongPeriod, StandingDocumentId = standing },
            new RepeatedReport { DocumentId = wrongForm, StandingDocumentId = standing }
        );
        await DbContext.SaveChangesAsync();
        await SetDocument(wrongIssuer, set => set.SetProperty(d => d.EquityIssuerId, other.Id));
        await DbContext
            .Set<RepeatedReport>()
            .Where(m => m.DocumentId == chain)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.StandingDocumentId, copy));
        var files = Substitute.For<IFileManager>();

        await Pass(markStored: false, listOnce: false, files);
        (await Marks()).Should().HaveCount(6);
        for (var pass = 0; pass < 2; pass++)
        {
            await Pass(markStored: false, listOnce: true, files);
            (await Marks()).Should().BeEquivalentTo([(copy, standing)]);
        }
        await files.DidNotReceive().OpenRead(Arg.Any<Equibles.Media.Data.Models.File>());
    }

    [Fact]
    public async Task Pass_InvalidMarksAcrossPages_DoesNotSkipAfterDeletion()
    {
        await SeedCompany();
        var standing = await Save(Text, First);
        var content = await DbContext.Set<Document>().Select(d => d.ContentId).SingleAsync();
        var copies = Enumerable
            .Range(0, 300)
            .Select(_ => new Document
            {
                EquityIssuerId = _company.Id,
                DocumentType = DocumentType.EsefAnnualReport,
                ReportingForDate = Period,
                ReportingDate = Later,
                ContentId = content,
            })
            .ToArray();
        DbContext.AddRange(copies);
        DbContext.AddRange(
            copies.Select(copy => new RepeatedReport
            {
                DocumentId = copy.Id,
                StandingDocumentId = standing,
            })
        );
        await DbContext.SaveChangesAsync();
        var ordered = copies.OrderBy(copy => copy.Id).ToArray();
        foreach (var copy in new[] { ordered[0], ordered[^1] })
            await SetDocument(
                copy.Id,
                set => set.SetProperty(d => d.ReportingForDate, DateOnly.MinValue)
            );

        await Pass(markStored: false, listOnce: true);

        (await Listed()).Should().BeEquivalentTo([standing, ordered[0].Id, ordered[^1].Id]);
    }

    [Fact]
    public async Task Pass_StandingCopyLeavesForm_ComparesTheSurvivorsDirectly()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var second = await Save(Text, Later);
        var third = await Save(Text, Later.AddDays(1));
        await Replace(third, Corrected);
        (await Marks()).Should().BeEquivalentTo([(second, first), (third, first)]);
        await SetDocument(first, set => set.SetProperty(d => d.DocumentType, DocumentType.Other));

        for (var pass = 0; pass < 2; pass++)
        {
            await Pass();
            (await Listed()).Should().BeEquivalentTo([first, second, third]);
        }

        await Replace(third, Text);
        (await Marks()).Should().BeEquivalentTo([(third, second)]);
        var correction = await Save(Corrected, Later);
        (await Listed()).Should().BeEquivalentTo([first, second, correction]);
    }

    [Fact]
    public async Task Save_OnlyMatchesARewrittenCopy_CannotHideANewReportBehindItsStandingCopy()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var second = await Save(Text, Later);
        await Replace(second, Corrected);
        var third = await Save(Corrected, Later.AddDays(1));

        await Pass();

        (await Marks()).Should().BeEquivalentTo([(second, first)]);
        (await Listed()).Should().BeEquivalentTo([first, third]);
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("form")]
    [InlineData("period")]
    public async Task ReplaceContent_IdentityMovesWhileWaiting_RollsBackTheStaleReplacement(
        string change
    )
    {
        await SeedCompany();
        var id = await Save(Text, First);
        var stale = await new DocumentRepository(DbContext).GetWithContent(id);
        await using var mover = Fixture.CreateDbContext();
        await using var transaction = await mover.Database.BeginTransactionAsync();
        var issuerId = _company.Id;
        if (change == "issuer")
        {
            var other = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAA",
                Name: "Other issuer"
            );
            mover.Add(other);
            await mover.SaveChangesAsync();
            issuerId = other.Id;
        }
        var period = change == "period" ? Period.AddYears(-1) : Period;
        var form = change == "form" ? DocumentType.EsefReport : DocumentType.EsefAnnualReport;
        await mover
            .Set<Document>()
            .Where(d => d.Id == id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(d => d.EquityIssuerId, issuerId)
                    .SetProperty(d => d.DocumentType, form)
                    .SetProperty(d => d.ReportingForDate, period)
                    .SetProperty(d => d.ChunkAttempts, 2)
            );

        var replace = Persistence().ReplaceContent(stale, Encoding.UTF8.GetBytes(Corrected));
        await WaitForBlockedWriter(replace, mover);
        await transaction.CommitAsync();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => replace);
        await using var verify = Fixture.CreateDbContext();
        var current = await verify.Set<Document>().SingleAsync();
        current.EquityIssuerId.Should().Be(issuerId);
        current.DocumentType.Should().Be(form);
        current.ReportingForDate.Should().Be(period);
        current.ContentId.Should().Be(stale.ContentId);
        current.ChunkAttempts.Should().Be(2);
    }

    [Fact]
    public async Task Apply_BatchMoves_ReconcilesBothPeriodsInsideTheGuardedTransaction()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var second = await Save(Text, Later);
        var third = await Save(Text, Later.AddDays(1));
        await Replace(third, Corrected);
        var joined = await Save(Text, Later, Period.AddYears(-1));
        var leaving = await Save(Text, Later.AddDays(2), Period.AddYears(-1));
        var source = new ReportKey(_company.Id, DocumentType.EsefAnnualReport, Period);
        var to = source with { ReportingForDate = Period.AddYears(-1) };
        var withoutPeriod = source with { ReportingForDate = DateOnly.MinValue };
        var reader = Substitute.For<IFileManager>();
        reader
            .OpenRead(Arg.Any<Equibles.Media.Data.Models.File>())
            .Returns(call =>
            {
                DbContext.Database.CurrentTransaction.Should().BeNull();
                return Files().OpenRead(call.Arg<Equibles.Media.Data.Models.File>());
            });
        var prepared = await Marker(reader)
            .PrepareMoves(
                [new ReportMove(leaving, to, withoutPeriod), new ReportMove(first, source, to)],
                CancellationToken.None
            );

        await using var services = new ServiceCollection()
            .AddScoped(_ => Fixture.CreateDbContext())
            .BuildServiceProvider();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var gate = new BalanceSheetRefusalGate(
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BalanceSheetRefusalGate>()
        );
        await using var lease = await gate.Hold(_company.Id, timeout.Token);
        await using var transaction = await DbContext.Database.BeginTransactionAsync(timeout.Token);
        await prepared.Apply(
            async token =>
            {
                await SetDocument(
                    first,
                    set => set.SetProperty(d => d.ReportingForDate, to.ReportingForDate)
                );
                await SetDocument(
                    leaving,
                    set => set.SetProperty(d => d.ReportingForDate, DateOnly.MinValue)
                );
            },
            timeout.Token
        );

        (await Marks())
            .Should()
            .BeEquivalentTo([(second, first), (third, first), (leaving, joined)]);
        (await Listed()).Should().BeEquivalentTo([first, second, third, leaving]);
        await transaction.CommitAsync(timeout.Token);
        (await Marks()).Should().BeEquivalentTo([(joined, first)]);
        await Pass();
        (await Marks()).Should().BeEquivalentTo([(joined, first)]);
    }

    [Theory]
    [InlineData("member")]
    [InlineData("content")]
    [InlineData("version")]
    [InlineData("mark")]
    public async Task Apply_ChangedInputs_RefusesBeforeWriting(string change)
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var copy = await Save(Text, Later);
        var source = new ReportKey(_company.Id, DocumentType.EsefAnnualReport, Period);
        var to = source with { DocumentType = DocumentType.EsefReport };
        var prepared = await Marker()
            .PrepareMoves([new ReportMove(first, source, to)], CancellationToken.None);
        switch (change)
        {
            case "member":
                await Save(Text, Later, form: to.DocumentType);
                break;
            case "content":
                await Replace(copy, Corrected);
                break;
            case "version":
                await SetDocument(copy, set => set.SetProperty(d => d.NormalizedContentVersion, 0));
                break;
            case "mark":
                await DbContext
                    .Set<RepeatedReport>()
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(m => m.ContentVersion, m => m.ContentVersion + 1)
                    );
                break;
        }

        await using var transaction = await DbContext.Database.BeginTransactionAsync();
        var apply = () =>
            prepared.Apply(
                _ => throw new InvalidOperationException("Stale write"),
                CancellationToken.None
            );
        await apply.Should().ThrowAsync<DbUpdateConcurrencyException>();
        await transaction.RollbackAsync();
        (await Marks()).Should().BeEquivalentTo([(copy, first)]);
    }

    [Fact]
    public async Task Apply_UnexpectedMetadata_RollsBackTheWriteAndKeepsTheLink()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var copy = await Save(Text, Later);
        var source = new ReportKey(_company.Id, DocumentType.EsefAnnualReport, Period);
        var to = source with { DocumentType = DocumentType.EsefReport };
        var prepared = await Marker()
            .PrepareMoves([new ReportMove(first, source, to)], CancellationToken.None);
        await using var transaction = await DbContext.Database.BeginTransactionAsync();

        var apply = () =>
            prepared.Apply(
                _ =>
                    SetDocument(
                        first,
                        set => set.SetProperty(d => d.ReportingForDate, DateOnly.MinValue)
                    ),
                CancellationToken.None
            );

        await apply.Should().ThrowAsync<DbUpdateConcurrencyException>();
        await transaction.RollbackAsync();
        (await DbContext.Set<Document>().Select(d => d.ReportingForDate).Distinct().SingleAsync())
            .Should()
            .Be(Period);
        (await Marks()).Should().BeEquivalentTo([(copy, first)]);
    }

    [Fact]
    public async Task Pass_DuringMove_WaitsAndKeepsTheNewlyProvenLink()
    {
        await SeedCompany();
        var standing = await Save(Text, First);
        var copy = await Save(Text, Later);
        await SetDocument(copy, set => set.SetProperty(d => d.ReportingForDate, DateOnly.MinValue));
        var to = new ReportKey(_company.Id, DocumentType.EsefAnnualReport, Period);
        var source = to with { ReportingForDate = DateOnly.MinValue };
        var prepared = await Marker()
            .PrepareMoves([new ReportMove(copy, source, to)], CancellationToken.None);
        await using var transaction = await DbContext.Database.BeginTransactionAsync();
        await prepared.Apply(
            _ => SetDocument(copy, set => set.SetProperty(d => d.ReportingForDate, Period)),
            CancellationToken.None
        );

        var cleanup = Pass(markStored: false, listOnce: true);
        await WaitForBlockedWriter(cleanup);
        await transaction.CommitAsync();
        await cleanup.WaitAsync(TimeSpan.FromSeconds(30));

        (await Marks()).Should().BeEquivalentTo([(copy, standing)]);
    }

    [Fact]
    public async Task Pass_MarkReplacedWhileWaiting_DoesNotDeleteANewerVersion()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var copy = await Save(Text, Later);
        await SetDocument(
            first,
            set => set.SetProperty(d => d.ReportingForDate, DateOnly.MinValue)
        );
        await using var transaction = await DbContext.Database.BeginTransactionAsync();
        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM "Document" WHERE "Id" = {first} FOR UPDATE"""
        );
        var cleanup = Pass(markStored: false, listOnce: true);
        await WaitForBlockedWriter(cleanup);
        await DbContext
            .Set<RepeatedReport>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(m => m.ContentVersion, m => m.ContentVersion + 1)
            );
        await transaction.CommitAsync();
        await cleanup.WaitAsync(TimeSpan.FromSeconds(30));

        (await Marks()).Should().BeEquivalentTo([(copy, first)]);
        await Pass(markStored: false, listOnce: true);
        (await Listed()).Should().BeEquivalentTo([first, copy]);
    }

    private async Task WaitForBlockedWriter(
        Task writer,
        Equibles.Data.EquiblesFinancialDbContext blocker = null
    )
    {
        var pid = ((NpgsqlConnection)(blocker ?? DbContext).Database.GetDbConnection()).ProcessID;
        await using var observer = Fixture.CreateDbContext();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (
            !await observer
                .Database.SqlQuery<bool>(
                    $"""SELECT EXISTS (SELECT FROM pg_stat_activity WHERE {pid} = ANY(pg_blocking_pids(pid))) AS "Value" """
                )
                .SingleAsync(timeout.Token)
        )
        {
            writer.IsCompleted.Should().BeFalse("the other transaction still holds the lock");
            await Task.Delay(20, timeout.Token);
        }
    }

    private Task<List<Guid>> Listed() =>
        new DocumentRepository(DbContext)
            .EachReportOnce(DbContext.Set<Document>())
            .Select(d => d.Id)
            .ToListAsync();

    // A later repair can move the standing copy to its proven period or form. The copy it leaves behind is a
    // report of its own again, and the one it joins is a repeat of it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pass_StandingCopyChangesPeriodOrForm_BringsTheSurvivorBack(bool period)
    {
        var newPeriod = period ? Period.AddYears(-1) : Period;
        var newForm = period ? DocumentType.EsefAnnualReport : DocumentType.EsefReport;
        var otherPeriod = Period.AddYears(-3);
        await SeedCompany();
        var moved = await Save(Text, First);
        var survivor = await Save(Text, Later);
        var joined = await Save(Text, Later, newPeriod, newForm);
        var untouched = await Save(Text, First, otherPeriod);
        var untouchedCopy = await Save(Text, Later, otherPeriod);
        (await Marks()).Should().BeEquivalentTo([(survivor, moved), (untouchedCopy, untouched)]);

        await SetDocument(
            moved,
            set =>
                set.SetProperty(d => d.ReportingForDate, newPeriod)
                    .SetProperty(d => d.DocumentType, newForm)
        );

        for (var pass = 0; pass < 2; pass++)
        {
            await Pass();

            (await Marks()).Should().BeEquivalentTo([(joined, moved), (untouchedCopy, untouched)]);
            (await Listed()).Should().BeEquivalentTo([moved, survivor, untouched]);
        }
    }

    [Fact]
    public async Task Lists_ShowEachReportOnce_AndKeepTheCorrection()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        await Save(Text, Later);
        var corrected = await Save(Corrected, Later);

        var lists = new SecDocumentService(
            new DocumentRepository(DbContext),
            NullLogger<SecDocumentService>(),
            repeatedReports: Once()
        );

        (await lists.GetRecentDocuments("XAMS:ADYEN"))
            .Select(d => d.Id)
            .Should()
            .BeEquivalentTo([first, corrected]);
        (await lists.CountDocuments("XAMS:ADYEN")).Should().Be(2);
        (await lists.CountDocuments(documentType: DocumentType.EsefAnnualReport)).Should().Be(2);
    }

    // The company also trades in the US, where its passages are found by ticker and the copies are excluded.
    [Fact]
    public async Task Searches_ReturnEachReportOnce_AndAnswerFromACopyAskedForByItsId()
    {
        await SeedCompany();
        var first = await Save(Text, First);
        var later = await Save(Text, Later);
        var corrected = await Save(Corrected, Later);
        AddChunk(first, First, Text);
        AddChunk(later, Later, Text);
        AddChunk(corrected, Later, Corrected);
        await DbContext.SaveChangesAsync();

        var chunks = new ChunkRepository(DbContext, Once());
        var searcher = new HybridChunkSearcher(
            chunks,
            new EmbeddingRepository(DbContext, Once()),
            embeddingClient: null,
            Options.Create(new HybridSearchOptions { Enabled = false }),
            Options.Create(new EmbeddingConfig()),
            NullLogger<HybridChunkSearcher>()
        );

        var listingId = _company.Presentation.Listing.Id.ToString();
        foreach (var symbol in new[] { "XAMS:ADYEN", "ADYEY", listingId })
        {
            (await searcher.Search("annual report revenue", 10, symbol))
                .Select(chunk => chunk.DocumentId)
                .Should()
                .BeEquivalentTo([first, corrected]);
            (
                await chunks
                    .BuildScopedFallbackQuery("annual report revenue", 10, symbol)
                    .ToListAsync()
            )
                .Select(chunk => chunk.DocumentId)
                .Should()
                .BeEquivalentTo([first, corrected]);
        }
        (await searcher.Search("annual report revenue", 10))
            .Should()
            .HaveCount(2)
            .And.Contain(chunk => chunk.DocumentId == corrected);
        (await chunks.HybridSearch("annual report revenue", 10, "XAMS:ADYEN", documentId: later))
            .Should()
            .ContainSingle();
    }

    private static IOptions<RepeatedReportOptions> Once() =>
        Options.Create(new RepeatedReportOptions { ListOnce = true });

    private async Task<List<(Guid, Guid)>> Marks()
    {
        await using var context = Fixture.CreateDbContext();
        return (await context.Set<RepeatedReport>().ToListAsync())
            .Select(mark => (mark.DocumentId, mark.StandingDocumentId))
            .ToList();
    }

    private async Task<RepeatedReportResult> Mark()
    {
        await using var transaction = await DbContext.Database.BeginTransactionAsync();
        var result = await Marker()
            .Mark(
                ReportKey.Of(_company.Id, DocumentType.EsefAnnualReport, Period),
                rebuildOlderTexts: true,
                CancellationToken.None
            );
        await transaction.CommitAsync();
        DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task<Dictionary<string, object>> Pass(
        bool markStored = true,
        bool listOnce = false,
        IFileManager files = null,
        ISecDocumentHtmlToMarkdownConverter converter = null,
        EsefVisualReportTestHandler visual = null,
        ReplayClock clock = null,
        RepeatedReportOptions live = null,
        CancellationToken token = default
    )
    {
        clock ??= new ReplayClock();
        await using var services = new ServiceCollection()
            .AddScoped(provider =>
            {
                clock.Scopes.Add(provider);
                return Fixture.CreateDbContext();
            })
            .AddScoped<RepeatedReportRepository>()
            .AddScoped<FileRepository>()
            .AddScoped(services =>
                files
                ?? FileManagerTestFactory.Create(services.GetRequiredService<FileRepository>())
            )
            .AddSingleton(NullLogger<RepeatedReportMarker>())
            .AddScoped<RepeatedReportMarker>()
            .AddScoped<DocumentRepository>()
            .AddScoped<ChunkRepository>()
            .AddScoped<DocumentImageRepository>()
            .AddScoped<DocumentImageService>()
            .AddSingleton(Substitute.For<IBufferedFileWriter>())
            .AddSingleton(Substitute.For<IBus>())
            .AddScoped<DocumentPersistenceService>()
            .AddScoped<IDocumentPersistenceService>(provider =>
                provider.GetRequiredService<DocumentPersistenceService>()
            )
            .AddSingleton(Substitute.For<ISecEdgarClient>())
            .AddSingleton<ISecDocumentHtmlNormalizer, SecDocumentHtmlNormalizer>()
            .AddSingleton(converter ?? new SecDocumentHtmlToMarkdownConverter())
            .AddSingleton((visual ?? new EsefVisualReportTestHandler()).Service())
            .AddSingleton(NullLogger<DocumentNormalizationBackfillService>())
            .AddScoped<DocumentNormalizationBackfillService>()
            .AddScoped<RepeatedReportReplay>()
            .BuildServiceProvider();
        var options = Substitute.For<IOptionsMonitor<RepeatedReportOptions>>();
        options.CurrentValue.Returns(
            live ?? new RepeatedReportOptions { MarkStored = markStored, ListOnce = listOnce }
        );
        var logger = NullLogger<RepeatedReportWorker>();
        using var worker = new Worker(
            services.GetRequiredService<IServiceScopeFactory>(),
            options,
            logger,
            clock
        );
        await worker.Cycle(token);
        return logger
            .ReceivedCalls()
            .Select(call => call.GetArguments().ElementAtOrDefault(2))
            .OfType<IEnumerable<KeyValuePair<string, object>>>()
            .SingleOrDefault(fields => fields.Any(field => field.Key == "ScanComplete"))
            ?.ToDictionary(field => field.Key, field => field.Value);
    }

    private sealed class Worker(
        IServiceScopeFactory scopes,
        IOptionsMonitor<RepeatedReportOptions> options,
        Microsoft.Extensions.Logging.ILogger<RepeatedReportWorker> logger,
        TimeProvider clock
    ) : RepeatedReportWorker(logger, scopes, null, options, clock)
    {
        public Task Cycle(CancellationToken token) => DoWork(token);
    }

    private async Task<Guid> Save(
        string text,
        DateOnly filed,
        DateOnly? period = null,
        DocumentType form = null
    )
    {
        var known = await DbContext.Set<Document>().Select(d => d.Id).ToListAsync();
        await Persistence()
            .Save(
                _company,
                Encoding.UTF8.GetBytes(text),
                "report.txt",
                form ?? DocumentType.EsefAnnualReport,
                filed,
                period ?? Period,
                "https://example.test/report",
                Guid.NewGuid().ToString("N")
            );
        DbContext.ChangeTracker.Clear();
        return await DbContext
            .Set<Document>()
            .Where(d => !known.Contains(d.Id))
            .Select(d => d.Id)
            .SingleAsync();
    }

    private async Task Replace(Guid documentId, string text)
    {
        var document = await new DocumentRepository(DbContext).GetWithContent(documentId);
        await Persistence().ReplaceContent(document, Encoding.UTF8.GetBytes(text));
        DbContext.ChangeTracker.Clear();
    }

    private Task SetDocument(
        Guid documentId,
        Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<Document>> set
    ) => DbContext.Set<Document>().Where(d => d.Id == documentId).ExecuteUpdateAsync(set);

    private IFileManager Files() => FileManagerTestFactory.Create(new FileRepository(DbContext));

    private RepeatedReportMarker Marker(IFileManager files = null) =>
        new(
            new RepeatedReportRepository(DbContext),
            new FileRepository(DbContext),
            files ?? Files(),
            NullLogger<RepeatedReportMarker>()
        );

    private DocumentPersistenceService Persistence(IBus bus = null, IFileManager reader = null) =>
        new(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            Files(),
            new DocumentImageService(
                new DocumentImageRepository(DbContext),
                new FileRepository(DbContext),
                Substitute.For<IBufferedFileWriter>()
            ),
            bus ?? Substitute.For<IBus>(),
            Marker(reader)
        );

    private async Task SeedCompany()
    {
        _company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ADYEY",
            Name: "Adyen N.V.",
            Cik: "0001800001"
        );
        _company.LegalEntityIdentifier = "2549001EPXH6NK7I2R78";
        var amsterdam = new EquitySecurity
        {
            Issuer = _company,
            EquityIssuerId = _company.Id,
            Isin = "NL0012969182",
        };
        amsterdam.Listings.Add(
            new EquityListing
            {
                Security = amsterdam,
                EquitySecurityId = amsterdam.Id,
                Ticker = "ADYEN",
                MarketCountryCode = "NL",
                MarketIdentifierCode = "XAMS",
                IdentityState = EquityIdentityState.Verified,
                IdentitySourceUrl = "https://example.test/euronext",
                TradingCurrency = "EUR",
                QuoteUnitMultiplier = 1m,
                Active = true,
            }
        );
        _company.Securities.Add(amsterdam);
        DbContext.Add(_company);
        await DbContext.SaveChangesAsync();
    }

    private void AddChunk(Guid documentId, DateOnly filed, string content) =>
        DbContext.Add(
            new Chunk
            {
                DocumentId = documentId,
                Index = 0,
                StartPosition = 0,
                EndPosition = content.Length,
                StartLineNumber = 1,
                Content = content,
                DocumentType = DocumentType.EsefAnnualReport,
                Ticker = "ADYEY",
                ReportingDate = DateTime.SpecifyKind(
                    filed.ToDateTime(TimeOnly.MinValue),
                    DateTimeKind.Utc
                ),
            }
        );
}
