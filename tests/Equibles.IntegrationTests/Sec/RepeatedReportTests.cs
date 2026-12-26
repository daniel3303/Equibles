using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Repositories;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A register and the public index each hold the same European annual report, and a register holds it again
/// after every change of its catalogue row. The copies are one report; a corrected one is another.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class RepeatedReportTests : ParadeDbMcpTestBase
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

    // Nine stored reports have no text; that they share it says nothing.
    [Fact]
    public async Task Save_EmptyTexts_AreNeverOneReport()
    {
        await SeedCompany();
        await Save("", First);
        await Save("", Later);

        (await Marks()).Should().BeEmpty();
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
                    .SetProperty(d => d.XbrlStatus, XbrlCaptureStatus.Captured)
                    .SetProperty(d => d.XbrlType, XbrlType.InlineIxbrl)
                    .SetProperty(d => d.XbrlContentId, envelope)
        );

        var result = await Mark();

        result.SentToRebuild.Should().Be(1);
        result.LeftApart.Should().Be(2);
        (await new DocumentRepository(DbContext).GetPendingNormalizedContent().ToListAsync())
            .Select(d => d.Id)
            .Should()
            .BeEquivalentTo([older]);
    }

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
            (
                await new DocumentRepository(DbContext)
                    .EachReportOnce(DbContext.Set<Document>())
                    .Select(d => d.Id)
                    .ToListAsync()
            )
                .Should()
                .BeEquivalentTo([moved, survivor, untouched]);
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

        foreach (var symbol in new[] { "XAMS:ADYEN", "ADYEY" })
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
        var result = await Marker()
            .Mark(
                ReportKey.Of(_company.Id, DocumentType.EsefAnnualReport, Period),
                rebuildOlderTexts: true,
                CancellationToken.None
            );
        DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task Pass()
    {
        var reports = await new RepeatedReportRepository(DbContext)
            .GetReportsWithCopies()
            .ToListAsync();
        foreach (var report in reports)
            await Marker().Mark(report, rebuildOlderTexts: true, CancellationToken.None);
        DbContext.ChangeTracker.Clear();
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

    private RepeatedReportMarker Marker() =>
        new(
            new RepeatedReportRepository(DbContext),
            new FileRepository(DbContext),
            Files(),
            NullLogger<RepeatedReportMarker>()
        );

    private DocumentPersistenceService Persistence() =>
        new(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            Files(),
            new DocumentImageService(
                new DocumentImageRepository(DbContext),
                new FileRepository(DbContext),
                Substitute.For<IBufferedFileWriter>()
            ),
            Substitute.For<IBus>(),
            Marker()
        );

    private async Task SeedCompany()
    {
        _company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ADYEY",
            Name: "Adyen N.V.",
            Cik: "0001800001"
        );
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
