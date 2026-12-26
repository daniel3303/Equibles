using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Repositories;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class DocumentNormalizationBackfillPostgresTests : ParadeDbMcpTestBase
{
    private const string Accession = "0001045810-26-000021";
    private const string SourceUrl =
        "https://www.sec.gov/Archives/edgar/data/1045810/0001045810-26-000021.txt";

    public DocumentNormalizationBackfillPostgresTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Backfill_ReplacesFileDeletesStaleChunksAndQueuesLockedRechunking()
    {
        var document = await SeedLegacyDocument("NVDA");
        var oldContentId = document.ContentId;
        DbContext
            .Set<Chunk>()
            .Add(
                new Chunk
                {
                    DocumentId = document.Id,
                    Index = 0,
                    StartPosition = 0,
                    EndPosition = 3,
                    StartLineNumber = 1,
                    Content = "old",
                    DocumentType = DocumentType.TenK,
                    Ticker = "NVDA",
                    ReportingDate = new DateTime(2026, 2, 25, 0, 0, 0, DateTimeKind.Utc),
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var secClient = Substitute.For<ISecEdgarClient>();
        secClient
            .GetDocumentContent(Accession, "0001045810", Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await using var concurrent = Fixture.CreateDbContext();
                await concurrent
                    .Set<Document>()
                    .Where(d => d.Id == document.Id)
                    .ExecuteUpdateAsync(setters =>
                        setters.SetProperty(d => d.Items, "concurrent-enrichment")
                    );
                return NvidiaSubmission;
            });

        var result = await BuildSut(secClient).Backfill(batchSize: 1);

        result.Replaced.Should().Be(1);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify
            .Set<Document>()
            .Include(d => d.Content)
                .ThenInclude(f => f.FileContent)
            .SingleAsync(d => d.Id == document.Id);
        saved.AccessionNumber.Should().Be(Accession);
        saved.NormalizedContentVersion.Should().Be(Document.NormalizedContentBuilderVersion);
        saved.ContentId.Should().NotBe(oldContentId);
        saved.Items.Should().Be("concurrent-enrichment");
        Encoding
            .UTF8.GetString(saved.Content.FileContent.Bytes)
            .Should()
            .Contain("| Compute & Networking | 193,479 | 116,193 | 77,286 | 67% |");
        (await verify.Set<Equibles.Media.Data.Models.File>().AnyAsync(f => f.Id == oldContentId))
            .Should()
            .BeFalse();
        var chunks = await verify
            .Set<Chunk>()
            .Where(c => c.DocumentId == document.Id)
            .OrderBy(c => c.Index)
            .ToListAsync();
        chunks.Should().BeEmpty();
        saved.ChunkedAt.Should().BeNull();
    }

    [Fact]
    public async Task Backfill_FailurePersistsDerivedAccessionAndStopsAtRetryCeiling()
    {
        var document = await SeedLegacyDocument("NVDAF");
        var secClient = Substitute.For<ISecEdgarClient>();
        secClient
            .GetDocumentContent(Accession, "0001045810", Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new HttpRequestException("SEC unavailable"));
        var sut = BuildSut(secClient);

        for (var attempt = 0; attempt < Document.MaxNormalizedContentAttempts; attempt++)
        {
            var result = await sut.Backfill(batchSize: 1);
            result.Failed.Should().Be(1);
        }

        var terminal = await sut.Backfill(batchSize: 1);

        terminal.Processed.Should().Be(0);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(d => d.Id == document.Id);
        saved.AccessionNumber.Should().Be(Accession);
        saved.NormalizedContentAttempts.Should().Be(Document.MaxNormalizedContentAttempts);
        saved.NormalizedContentVersion.Should().Be(0);
    }

    // The by-id entry has its own pending read, so it runs where the provider translates it.
    [Fact]
    public async Task Backfill_ByDocumentId_RebuildsTheNamedDocument()
    {
        var document = await SeedLegacyDocument("NVDAI");
        var secClient = Substitute.For<ISecEdgarClient>();
        secClient
            .GetDocumentContent(Accession, "0001045810", Arg.Any<CancellationToken>())
            .Returns(NvidiaSubmission);

        var result = await BuildSut(secClient).Backfill([document.Id]);

        result.Replaced.Should().Be(1);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(d => d.Id == document.Id);
        saved.NormalizedContentVersion.Should().Be(Document.NormalizedContentBuilderVersion);
    }

    [Fact]
    public async Task Backfill_DocumentRebuiltSinceTheBatchWasRead_IsLeftAlone()
    {
        var first = await SeedLegacyDocument("NVDAA");
        DbContext.Add(
            new Document
            {
                EquityIssuerId = first.EquityIssuerId,
                DocumentType = DocumentType.TenK,
                ReportingDate = new DateOnly(2025, 2, 25),
                ReportingForDate = new DateOnly(2025, 1, 26),
                AccessionNumber = Accession,
                Content = new Equibles.Media.Data.Models.File
                {
                    Name = "older",
                    Extension = "txt",
                    ContentType = "text/plain",
                    FileContent = new Equibles.Media.Data.Models.FileContent
                    {
                        Bytes = "older body"u8.ToArray(),
                    },
                },
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var secClient = Substitute.For<ISecEdgarClient>();
        secClient
            .GetDocumentContent(Accession, "0001045810", Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                // Another pass rebuilds both while the first is fetched.
                await using var concurrent = Fixture.CreateDbContext();
                await concurrent
                    .Set<Document>()
                    .ExecuteUpdateAsync(setters =>
                        setters.SetProperty(
                            d => d.NormalizedContentVersion,
                            Document.NormalizedContentBuilderVersion
                        )
                    );
                return NvidiaSubmission;
            });

        var result = await BuildSut(secClient).Backfill(batchSize: 2);

        result.Processed.Should().Be(1);
        await secClient
            .Received(1)
            .GetDocumentContent(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Backfill_PersistenceFailurePersistsAttemptsAndStopsAtRetryCeiling()
    {
        var document = await SeedLegacyDocument("NVDAP");
        var secClient = Substitute.For<ISecEdgarClient>();
        secClient
            .GetDocumentContent(Accession, "0001045810", Arg.Any<CancellationToken>())
            .Returns(NvidiaSubmission);
        var persistence = Substitute.For<IDocumentPersistenceService>();
        persistence
            .ReplaceContent(Arg.Any<Document>(), Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new IOException("content store unavailable"));
        var sut = BuildSut(secClient, persistence);

        for (var attempt = 0; attempt < Document.MaxNormalizedContentAttempts; attempt++)
        {
            var result = await sut.Backfill(batchSize: 1);
            result.Failed.Should().Be(1);
        }

        var terminal = await sut.Backfill(batchSize: 1);

        terminal.Processed.Should().Be(0);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(d => d.Id == document.Id);
        saved.NormalizedContentAttempts.Should().Be(Document.MaxNormalizedContentAttempts);
        saved.NormalizedContentVersion.Should().Be(0);
    }

    [Fact]
    public async Task Backfill_UnchangedFileKeepsBlobAndQueuesLockedRechunking()
    {
        var normalized = new SecDocumentHtmlToMarkdownConverter().Convert(
            new SecDocumentHtmlNormalizer().Normalize(NvidiaSubmission)
        );
        var document = await SeedLegacyDocument("NVDAU", Encoding.UTF8.GetBytes(normalized));
        var originalContentId = document.ContentId;
        DbContext
            .Set<Chunk>()
            .Add(
                new Chunk
                {
                    DocumentId = document.Id,
                    Index = 0,
                    StartPosition = 0,
                    EndPosition = normalized.Length,
                    StartLineNumber = 1,
                    Content = normalized.Replace('\n', ' '),
                    DocumentType = DocumentType.TenK,
                    Ticker = "NVDAU",
                    ReportingDate = new DateTime(2026, 2, 25, 0, 0, 0, DateTimeKind.Utc),
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var secClient = Substitute.For<ISecEdgarClient>();
        secClient
            .GetDocumentContent(Accession, "0001045810", Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await using var concurrent = Fixture.CreateDbContext();
                await concurrent
                    .Set<Document>()
                    .Where(d => d.Id == document.Id)
                    .ExecuteUpdateAsync(setters =>
                        setters.SetProperty(d => d.Items, "concurrent-enrichment")
                    );
                return NvidiaSubmission;
            });

        var result = await BuildSut(secClient).Backfill(batchSize: 1);

        result.Unchanged.Should().Be(1);
        result.Replaced.Should().Be(0);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(d => d.Id == document.Id);
        saved.ContentId.Should().Be(originalContentId);
        saved.Items.Should().Be("concurrent-enrichment");
        var chunks = await verify
            .Set<Chunk>()
            .Where(c => c.DocumentId == document.Id)
            .OrderBy(c => c.Index)
            .ToListAsync();
        chunks.Should().BeEmpty();
        saved.ChunkedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("EsefAnnualReport", 1, false, false)]
    [InlineData("EsefReport", 1, false, false)]
    [InlineData("EsefAnnualReport", 2, false, false)]
    [InlineData("EsefReport", 2, false, false)]
    [InlineData("EsefAnnualReport", 3, false, false)]
    [InlineData("EsefReport", 3, false, false)]
    [InlineData("EsefAnnualReport", 4, false, false)]
    [InlineData("EsefReport", 4, false, false)]
    [InlineData("EsefAnnualReport", 4, true, false)]
    [InlineData("EsefReport", 4, true, false)]
    [InlineData("EsefAnnualReport", 4, true, true)]
    [InlineData("EsefAnnualReport", 5, false, false)]
    [InlineData("EsefReport", 5, false, false)]
    public async Task Backfill_EsefReplacesOnlyDerivedContentAndFinishesItsQueueEntry(
        string form,
        int version,
        bool json,
        bool noNotes
    )
    {
        var document = await SeedLegacyDocument(
            "ESEF",
            version == 5 ? "readable older text"u8.ToArray() : []
        );
        document.NormalizedContentVersion = version;
        var original = GzipCompressor.Compress(
            Encoding.UTF8.GetBytes(
                json
                    ? (
                        noNotes
                            ? JsonReport.Replace("DisclosureOfBorrowingsExplanatory", "Borrowings")
                            : JsonReport
                    )
                    : "<html xmlns='http://www.w3.org/1999/xhtml'><head><title/></head><body><p>Retained annual report</p></body></html>"
            )
        );
        document.DocumentType = DocumentType.FromValue(form);
        document.Issuer.Cik = null;
        document.AccessionNumber = "esef:retained";
        document.XbrlType = json ? XbrlType.JsonXbrl : XbrlType.InlineIxbrl;
        document.Issuer.LegalEntityIdentifier = "2549001EPXH6NK7I2R78";
        document.ReportingForDate = new DateOnly(2025, 12, 31);
        document.XbrlStatus = XbrlCaptureStatus.Captured;
        document.XbrlContent = new Equibles.Media.Data.Models.File
        {
            Name = "original",
            Extension = "gz",
            ContentType = "application/gzip",
            FileContent = new Equibles.Media.Data.Models.FileContent { Bytes = original },
        };
        document.ChunkedAt = DateTime.UtcNow;
        DbContext.Add(document.XbrlContent);
        await DbContext.SaveChangesAsync();
        var originalId = document.XbrlContentId;
        var oldTextId = document.ContentId;
        DbContext.ChangeTracker.Clear();
        var client = Substitute.For<ISecEdgarClient>();
        var sut = BuildSut(client);

        var result = await sut.Backfill(1);

        result.Replaced.Should().Be(noNotes ? 0 : 1);
        result.Unchanged.Should().Be(noNotes ? 1 : 0);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify
            .Set<Document>()
            .Include(d => d.Content)
                .ThenInclude(f => f.FileContent)
            .Include(d => d.XbrlContent)
                .ThenInclude(f => f.FileContent)
            .SingleAsync(d => d.Id == document.Id);
        saved.XbrlContentId.Should().Be(originalId);
        saved.XbrlContent.FileContent.Bytes.Should().Equal(original);
        if (noNotes)
            saved.ContentId.Should().Be(oldTextId);
        else
            saved.ContentId.Should().NotBe(oldTextId);
        var text = Encoding.UTF8.GetString(saved.Content.FileContent.Bytes);
        if (noNotes)
            text.Should().BeEmpty();
        else
            text.Should().Contain("Retained annual report");
        saved.ChunkedAt.Should().BeNull();
        saved
            .NormalizedContentVersion.Should()
            .Be(Document.ContentBuilderVersion(DocumentType.EsefAnnualReport));
        (await sut.Backfill(1)).Processed.Should().Be(0);
        await client.DidNotReceiveWithAnyArgs().GetDocumentContent(default, default, default);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task Backfill_UnchangedReadableEsef_PreservesIndexedChunksAndCompletesReplay(
        int version
    )
    {
        const string html = "<html><body><p>Readable retained report.</p></body></html>";
        var text = EsefReportContent.Build(
            html,
            new SecDocumentHtmlNormalizer(),
            new SecDocumentHtmlToMarkdownConverter()
        );
        var document = await SeedLegacyDocument("ESEF", text);
        document.DocumentType = DocumentType.EsefReport;
        document.NormalizedContentVersion = version;
        document.Issuer.Cik = null;
        document.XbrlType = XbrlType.InlineIxbrl;
        document.XbrlStatus = XbrlCaptureStatus.Captured;
        document.XbrlContent = new Equibles.Media.Data.Models.File
        {
            Name = "retained",
            Extension = "gz",
            ContentType = "application/gzip",
            FileContent = new Equibles.Media.Data.Models.FileContent
            {
                Bytes = GzipCompressor.Compress(Encoding.UTF8.GetBytes(html)),
            },
        };
        document.ChunkedAt = DateTime.UtcNow;
        document.ChunkAttempts = 2;
        var chunkedAt = document.ChunkedAt;
        var contentId = document.ContentId;
        DbContext.Add(document.XbrlContent);
        var chunk = new Chunk
        {
            DocumentId = document.Id,
            Index = 0,
            StartPosition = 0,
            EndPosition = text.Length,
            StartLineNumber = 1,
            Content = Encoding.UTF8.GetString(text),
            DocumentType = DocumentType.EsefReport,
            ReportingDate = document.ReportingDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        };
        DbContext.Add(chunk);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var client = Substitute.For<ISecEdgarClient>();
        var sut = BuildSut(client);

        var result = await sut.Backfill(1);

        result.Unchanged.Should().Be(1);
        result.Failed.Should().Be(0);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(row => row.Id == document.Id);
        saved.ContentId.Should().Be(contentId);
        saved.ChunkedAt.Should().BeCloseTo(chunkedAt.Value, TimeSpan.FromMilliseconds(1));
        saved.ChunkAttempts.Should().Be(2);
        saved
            .NormalizedContentVersion.Should()
            .Be(Document.ContentBuilderVersion(DocumentType.EsefAnnualReport));
        saved.NormalizedContentAttempts.Should().Be(0);
        (await verify.Set<Chunk>().SingleAsync(row => row.DocumentId == document.Id))
            .Id.Should()
            .Be(chunk.Id);
        (await sut.Backfill(1)).Processed.Should().Be(0);
        await client.DidNotReceiveWithAnyArgs().GetDocumentContent(default, default, default);
    }

    [Fact]
    public async Task Backfill_UnchangedReadableFundReportReplacedAfterComparison_SavesNoStaleSections()
    {
        const string submission = """
            <SEC-HEADER>
            <SERIES>
            <SERIES-ID>S000000001
            <SERIES-NAME>Growth Fund
            </SERIES>
            <SERIES>
            <SERIES-ID>S000000002
            <SERIES-NAME>Value Fund
            </SERIES>
            </SEC-HEADER>
            <DOCUMENT>
            <TYPE>N-CSR
            <FILENAME>funds.htm
            <TEXT>
            <html><body>
            <p>Growth Fund</p><p>Alpha was the largest position.</p>
            <p>Value Fund</p><p>Beta was the largest position.</p>
            </body></html>
            </TEXT>
            </DOCUMENT>
            """;
        var normalized = new SecDocumentHtmlToMarkdownConverter().Convert(
            new SecDocumentHtmlNormalizer().Normalize(submission)
        );
        var document = await SeedLegacyDocument("FUNDC", Encoding.UTF8.GetBytes(normalized));
        document.NormalizedContentVersion = Document.FirstContentBuilderVersion;
        document.AccessionNumber = Accession;
        await DbContext.SaveChangesAsync();
        var oldContentId = document.ContentId;
        DbContext.ChangeTracker.Clear();

        var secClient = Substitute.For<ISecEdgarClient>();
        secClient
            .GetDocumentContent(Accession, "0001045810", Arg.Any<CancellationToken>())
            .Returns(submission);

        var realFiles = CreateFileManager();
        var interceptingFiles = Substitute.For<IFileManager>();
        Guid replacedContentId = Guid.Empty;
        interceptingFiles
            .GetContent(Arg.Is<Equibles.Media.Data.Models.File>(f => f.Id == oldContentId))
            .Returns(async call =>
            {
                var bytes = await realFiles.GetContent(call.Arg<Equibles.Media.Data.Models.File>());
                await using var concurrent = Fixture.CreateDbContext();
                var concurrentFiles = FileManagerTestFactory.Create(
                    new FileRepository(concurrent),
                    pendingBlobDeletionRepository: new PendingBlobDeletionRepository(concurrent)
                );
                var concurrentPersistence = new DocumentPersistenceService(
                    new DocumentRepository(concurrent),
                    new ChunkRepository(concurrent),
                    concurrentFiles,
                    new DocumentImageService(
                        new DocumentImageRepository(concurrent),
                        new FileRepository(concurrent),
                        Substitute.For<IBufferedFileWriter>()
                    ),
                    Substitute.For<IBus>()
                );
                var concurrentDoc = await new DocumentRepository(concurrent).Get(document.Id);
                await concurrentPersistence.ReplaceContent(
                    concurrentDoc,
                    "Cover\n\nValue Fund\n\nGamma\n"u8.ToArray()
                );
                replacedContentId = concurrentDoc.ContentId;
                return bytes;
            });

        var sut = new DocumentNormalizationBackfillService(
            new DocumentRepository(DbContext),
            secClient,
            new SecDocumentHtmlNormalizer(),
            new SecDocumentHtmlToMarkdownConverter(),
            interceptingFiles,
            CreatePersistence(realFiles),
            new EsefVisualReportTestHandler().Service(),
            Substitute.For<ILogger<DocumentNormalizationBackfillService>>()
        );

        var result = await sut.Backfill(batchSize: 1);

        result.Failed.Should().Be(1);
        result.Unchanged.Should().Be(0);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(row => row.Id == document.Id);
        saved.ContentId.Should().Be(replacedContentId);
        saved.NormalizedContentVersion.Should().Be(Document.FirstContentBuilderVersion);
        saved.NormalizedContentAttempts.Should().Be(1);
        (await verify.Set<DocumentFundSection>().AnyAsync(row => row.DocumentId == document.Id))
            .Should()
            .BeFalse();
        (await verify.Set<DocumentFundSeries>().AnyAsync(row => row.DocumentId == document.Id))
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task Backfill_ReadableEsefWithSizeRefusal_PersistsFailureWithoutErasingText()
    {
        var document = await SeedLegacyDocument("ESEF", "Readable original body"u8.ToArray());
        document.DocumentType = DocumentType.EsefReport;
        document.NormalizedContentVersion = 1;
        document.Issuer.Cik = null;
        document.XbrlType = XbrlType.InlineIxbrl;
        document.XbrlStatus = XbrlCaptureStatus.Captured;
        var html =
            "<html><body><p>"
            + new string('a', EsefReportContent.MaxRetrievalHtmlChars + 1)
            + "</p></body></html>";
        document.XbrlContent = new Equibles.Media.Data.Models.File
        {
            Name = "retained",
            Extension = "gz",
            ContentType = "application/gzip",
            FileContent = new Equibles.Media.Data.Models.FileContent
            {
                Bytes = GzipCompressor.Compress(Encoding.UTF8.GetBytes(html)),
            },
        };
        var contentId = document.ContentId;
        DbContext.Add(document.XbrlContent);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var result = await BuildSut(Substitute.For<ISecEdgarClient>()).Backfill(1);

        result.Failed.Should().Be(1);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify
            .Set<Document>()
            .Include(row => row.Content)
                .ThenInclude(file => file.FileContent)
            .SingleAsync(row => row.Id == document.Id);
        saved.ContentId.Should().Be(contentId);
        saved.Content.FileContent.Bytes.Should().Equal("Readable original body"u8.ToArray());
        saved.NormalizedContentVersion.Should().Be(1);
        saved.NormalizedContentAttempts.Should().Be(Document.MaxNormalizedContentAttempts);
    }

    [Fact]
    public async Task Backfill_ZeroVersionJsonWithoutNotes_KeepsReadableBody()
    {
        var document = await SeedLegacyDocument("ESEF", "Readable original body"u8.ToArray());
        var contentId = document.ContentId;
        document.DocumentType = DocumentType.EsefReport;
        document.ReportingForDate = new DateOnly(2025, 12, 31);
        document.Issuer.LegalEntityIdentifier = "2549001EPXH6NK7I2R78";
        document.XbrlType = XbrlType.JsonXbrl;
        document.XbrlStatus = XbrlCaptureStatus.Captured;
        document.XbrlContent = new Equibles.Media.Data.Models.File
        {
            Name = "retained",
            Extension = "gz",
            ContentType = "application/gzip",
            FileContent = new Equibles.Media.Data.Models.FileContent
            {
                Bytes = GzipCompressor.Compress(
                    Encoding.UTF8.GetBytes(
                        JsonReport.Replace("DisclosureOfBorrowingsExplanatory", "Borrowings")
                    )
                ),
            },
        };
        DbContext.Add(document.XbrlContent);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        await BuildSut(Substitute.For<ISecEdgarClient>()).Backfill(1);
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync();
        saved.ContentId.Should().Be(contentId);
        saved.NormalizedContentVersion.Should().Be(0);
        saved.NormalizedContentAttempts.Should().Be(Document.MaxNormalizedContentAttempts);
    }

    internal const string JsonReport = """
        {"documentInfo":{"documentType":"https://xbrl.org/2021/xbrl-json",
        "namespaces":{"ifrs-full":"https://xbrl.ifrs.org/taxonomy/2024-03-27/ifrs-full",
        "scheme":"http://standards.iso.org/iso/17442","iso4217":"http://www.xbrl.org/2003/iso4217"},
        "taxonomy":["https://example.test/taxonomy.xsd"]},"facts":{
        "assets":{"value":"100","dimensions":{"concept":"ifrs-full:Assets",
        "entity":"scheme:2549001EPXH6NK7I2R78","period":"2026-01-01T00:00:00","unit":"iso4217:EUR"}},
        "notes":{"value":"<p>Retained annual report borrowing note.</p>","dimensions":{
        "concept":"ifrs-full:DisclosureOfBorrowingsExplanatory","entity":"scheme:2549001EPXH6NK7I2R78",
        "period":"2025-01-01T00:00:00/2026-01-01T00:00:00","language":"en"}}}}
        """;

    private async Task<Document> SeedLegacyDocument(string ticker, byte[] content = null)
    {
        EquityIssuer company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: "NVIDIA Corporation",
            Cik: "0001045810"
        );
        DbContext.Set<EquityIssuer>().Add(company);
        await DbContext.SaveChangesAsync();

        var fileManager = CreateFileManager();
        await CreatePersistence(fileManager)
            .Save(
                company,
                content ?? "legacy table body"u8.ToArray(),
                $"{ticker}-2026-10k.txt",
                DocumentType.TenK,
                new DateOnly(2026, 2, 25),
                new DateOnly(2026, 1, 25),
                SourceUrl,
                accessionNumber: ""
            );

        var document = await DbContext
            .Set<Document>()
            .SingleAsync(d => d.EquityIssuerId == company.Id);
        document.NormalizedContentVersion = 0;
        await DbContext.SaveChangesAsync();
        return document;
    }

    private DocumentNormalizationBackfillService BuildSut(
        ISecEdgarClient secClient,
        IDocumentPersistenceService persistenceService = null
    )
    {
        var fileManager = CreateFileManager();
        return new DocumentNormalizationBackfillService(
            new DocumentRepository(DbContext),
            secClient,
            new SecDocumentHtmlNormalizer(),
            new SecDocumentHtmlToMarkdownConverter(),
            fileManager,
            persistenceService ?? CreatePersistence(fileManager),
            new EsefVisualReportTestHandler().Service(),
            Substitute.For<ILogger<DocumentNormalizationBackfillService>>()
        );
    }

    private FileManager CreateFileManager() =>
        FileManagerTestFactory.Create(
            new FileRepository(DbContext),
            pendingBlobDeletionRepository: new PendingBlobDeletionRepository(DbContext)
        );

    private DocumentPersistenceService CreatePersistence(FileManager fileManager) =>
        new(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            fileManager,
            new DocumentImageService(
                new DocumentImageRepository(DbContext),
                new FileRepository(DbContext),
                Substitute.For<IBufferedFileWriter>()
            ),
            Substitute.For<IBus>()
        );

    [Fact]
    public void OrderedWorkSet_MatchesTheBackfillIndex()
    {
        var sql = new DocumentRepository(DbContext)
            .GetOrderedPendingNormalizedContent(includeAllDocumentTypes: false)
            .Take(16)
            .ToQueryString();

        sql.Should()
            .Contain(
                "ORDER BY d.\"DocumentType\", d.\"NormalizedContentVersion\", d.\"NormalizedContentAttempts\", d.\"ReportingDate\" DESC, d.\"Id\""
            );

        var entity = DbContext
            .GetService<IDesignTimeModel>()
            .Model.FindEntityType(typeof(Document));
        var index = entity.GetIndexes().Single(i => i.Name == "IX_Document_NormalizationBackfill");
        index
            .Properties.Select(property => property.Name)
            .Should()
            .Equal(
                nameof(Document.DocumentType),
                nameof(Document.NormalizedContentVersion),
                nameof(Document.NormalizedContentAttempts),
                nameof(Document.ReportingDate),
                nameof(Document.Id)
            );
        index.IsDescending.Should().Equal(false, false, false, true, false);
    }

    private const string NvidiaSubmission = """
        <DOCUMENT>
        <TYPE>10-K
        <FILENAME>nvda-20260125.htm
        <TEXT>
        <html><body><table>
        <tr><td></td><td>Jan 25, 2026</td><td></td><td>Jan 26, 2025</td><td></td><td>$ Change</td><td></td><td>% Change</td><td></td></tr>
        <tr><td>Compute &amp; Networking</td><td>$</td><td>193,479</td><td>$</td><td>116,193</td><td>$</td><td>77,286</td><td>67</td><td>%</td></tr>
        <tr><td>Graphics</td><td></td><td>22,459</td><td></td><td>14,304</td><td></td><td>8,155</td><td>57</td><td>%</td></tr>
        <tr><td>Total</td><td>$</td><td>215,938</td><td>$</td><td>130,497</td><td>$</td><td>85,441</td><td>65</td><td>%</td></tr>
        </table></body></html>
        </TEXT>
        </DOCUMENT>
        """;
}
