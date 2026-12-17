using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Media.Repositories;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.BusinessLogic.TableLoss;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class FilingTextReplacementServiceTests : ParadeDbMcpTestBase
{
    private const string Original = """
        <section data-asfiled-type="EX-99.1">
        <p>Revenue grew on strong demand.</p>
        <table>
          <tr><td></td><td>June 30, 2026</td><td>December 31, 2025</td></tr>
          <tr><td>Cash</td><td>1,250</td><td>1,100</td></tr>
          <tr><td>Goodwill</td><td>28,772</td><td>28,772</td></tr>
        </table>
        </section>
        """;

    private const string Whole = """
        Revenue grew on strong demand.

        |  | June 30, 2026 | December 31, 2025 |
        | --- | --- | --- |
        | Cash | 1,250 | 1,100 |
        | Goodwill | 28,772 | 28,772 |
        """;

    private static readonly string Damaged = Whole.Replace("| 1,250 |", "|  |");
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private static readonly SecDocumentHtmlNormalizer Normalizer = new();
    private static readonly SecDocumentHtmlToMarkdownConverter Converter = new();

    private EquityIssuer _issuer;

    public FilingTextReplacementServiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "FTR",
            Name: "Filing Text Replacement",
            Cik: "0000000001"
        );
        DbContext.Set<EquityIssuer>().Add(_issuer);
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task ReplaceBatch_DamagedFiling_ReplacesTheTextAndRecordsIt()
    {
        var document = await Seed(Damaged);
        await Check();

        var result = await Run();

        result.Replaced.Should().Be(1);
        result.Processed.Should().Be(1);
        await using var verify = Fixture.CreateDbContext();
        var saved = await Load(verify, document.Id);
        saved.ContentId.Should().NotBe(document.ContentId);
        Text(saved).Should().Contain("| Cash | 1,250 | 1,100 |").And.Contain("strong demand");
        saved.NormalizedContentVersion.Should().Be(Document.NormalizedContentBuilderVersion);
        saved.ChunkedAt.Should().BeNull();
        (await verify.Set<Chunk>().AnyAsync()).Should().BeFalse();
        (await verify.Set<File>().AnyAsync(f => f.Id == document.ContentId)).Should().BeFalse();

        var check = await verify.Set<FilingTableLossCheck>().SingleAsync();
        check.ReplacedAt.Should().Be(Now.UtcDateTime);
        check.ReplacedContentId.Should().Be(document.ContentId);
        check.ReplacedDetectorVersion.Should().Be(FilingTableLossDetector.Version);
        check.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        check.Deferral.Should().BeNull();
        check.RebuildAttempts.Should().Be(0);
    }

    [Fact]
    public async Task ReplaceBatch_CleanAmbiguousAndNotCompared_AreNeverTouched()
    {
        var clean = await Seed(Whole);
        var ambiguous = await Seed(Whole.Replace("| 1,250 | 1,100 |", "| 1,100 | 1,250 |"));
        var tooLarge = await Seed(Damaged, d => d.AsFiledHtmlUncompressedSize = long.MaxValue);
        var totals = await Check();
        totals.Clean.Should().Be(1);
        totals.Ambiguous.Should().Be(1);
        totals.NotCompared.Should().Be(1);

        (await Run()).Processed.Should().Be(0);

        await AssertUntouched(clean);
        await AssertUntouched(ambiguous);
        await AssertUntouched(tooLarge);
    }

    [Fact]
    public async Task ReplaceBatch_ContentOnlyTheStoredTextHolds_IsDeferredOnce()
    {
        var document = await Seed(Damaged + "\n\nGuidance was raised to $9,100 million.");
        await Check();

        var result = await Run();

        result.Deferred.Should().Equal(Only(FilingTextDeferral.StoredOnlyContent));
        (await Run()).Processed.Should().Be(0);
        await AssertUntouched(document);
        await using var verify = Fixture.CreateDbContext();
        var check = await verify.Set<FilingTableLossCheck>().SingleAsync();
        check.Deferral.Should().Be(FilingTextDeferral.StoredOnlyContent);
        check.DeferralDetail.Should().Be("0 tables, 0 figures, 1 lines");
        check.ReplacedAt.Should().BeNull();
    }

    // The check of this filing counted nothing of the kind; the rebuild finds it on its own.
    [Theory]
    [InlineData(
        "\n\nRevenue grew on strong demand.",
        FilingTextDeferral.ProseLost,
        "Revenue grew on strong demand."
    )]
    [InlineData("\n| Backlog | 6,543 | 6,001 |", FilingTextDeferral.FiguresLost, "6543 | 6001")]
    public async Task ReplaceBatch_RebuildLosesContent_IsDeferredOnce(
        string added,
        FilingTextDeferral deferral,
        string detail
    )
    {
        var document = await Seed(Damaged + added);
        await Check();
        await DbContext
            .Set<FilingTableLossCheck>()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(c => c.StoredOnlyTables, 0)
                    .SetProperty(c => c.StoredOnlyFigures, 0)
                    .SetProperty(c => c.StoredOnlyLines, 0)
            );

        (await Run()).Deferred.Should().Equal(Only(deferral));
        (await Run()).Processed.Should().Be(0);

        await AssertUntouched(document);
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<FilingTableLossCheck>().SingleAsync()).DeferralDetail.Should().Be(detail);
    }

    [Fact]
    public async Task ReplaceBatch_NewTextIsNotClean_IsDeferredAndKeepsItsChunks()
    {
        var document = await Seed(Damaged);
        await Check();
        // Writes the stored text again, so this is also the filing whose new text is identical.
        var calls = 0;
        var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
        converter.Convert(Arg.Any<string>()).Returns(_ => calls++ == 0 ? Damaged : Whole);

        var result = await Run(converter: converter);

        result.Deferred.Should().Equal(Only(FilingTextDeferral.NotClean));
        await AssertUntouched(document);
    }

    [Fact]
    public async Task ReplaceBatch_CheckOfAnotherTextPageOrDetector_IsNotUsed()
    {
        var text = await Seed(Damaged);
        var page = await Seed(Damaged);
        var detector = await Seed(Damaged);
        var rebuilt = await Seed(Damaged);
        await Check();
        await Change(text, c => c.SetProperty(x => x.ContentId, Guid.NewGuid()));
        await Change(page, c => c.SetProperty(x => x.OriginalContentId, Guid.NewGuid()));
        await Change(
            detector,
            c => c.SetProperty(x => x.DetectorVersion, FilingTableLossDetector.Version - 1)
        );
        await DbContext
            .Set<Document>()
            .Where(d => d.Id == rebuilt.Id)
            .ExecuteUpdateAsync(s =>
                s.SetProperty(d => d.NormalizedContentVersion, Document.FirstContentBuilderVersion)
            );

        (await Run()).Processed.Should().Be(0);
    }

    // Another writer commits its text while this one is made.
    [Fact]
    public async Task ReplaceBatch_TextReplacedMeanwhile_KeepsTheOtherText()
    {
        var document = await Seed(Damaged);
        await Check();
        var other = TextFile("Another text."u8.ToArray());
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<File>())
            .Returns(call =>
            {
                using var concurrent = Fixture.CreateDbContext();
                if (!concurrent.Set<File>().Any(f => f.Id == other.Id))
                {
                    concurrent.Add(other);
                    concurrent.SaveChanges();
                    concurrent
                        .Set<Document>()
                        .Where(d => d.Id == document.Id)
                        .ExecuteUpdate(s => s.SetProperty(d => d.ContentId, other.Id));
                }
                return call.Arg<File>().FileContent.Bytes;
            });

        var result = await Run(files);

        result.Deferred.Should().Equal(Only(FilingTextDeferral.TextChanged));
        await using var verify = Fixture.CreateDbContext();
        var saved = await Load(verify, document.Id);
        Text(saved).Should().Be("Another text.");
        saved.ChunkedAt.Should().NotBeNull();
        saved.NormalizedContentVersion.Should().Be(0);
        (await verify.Set<Chunk>().CountAsync()).Should().Be(1);
        var check = await verify.Set<FilingTableLossCheck>().SingleAsync();
        check.Deferral.Should().Be(FilingTextDeferral.TextChanged);
        check.ReplacedAt.Should().BeNull();
    }

    // The page is captured again while the text is made from the one before.
    [Fact]
    public async Task ReplaceBatch_PageReplacedMeanwhile_KeepsTheStoredText()
    {
        var document = await Seed(Damaged);
        await Check();
        var other = TextFile(GzipCompressor.Compress("<p>Another page.</p>"u8.ToArray()));
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<File>())
            .Returns(call =>
            {
                using var concurrent = Fixture.CreateDbContext();
                if (!concurrent.Set<File>().Any(f => f.Id == other.Id))
                {
                    concurrent.Add(other);
                    concurrent.SaveChanges();
                    concurrent
                        .Set<Document>()
                        .Where(d => d.Id == document.Id)
                        .ExecuteUpdate(s => s.SetProperty(d => d.AsFiledHtmlContentId, other.Id));
                }
                return call.Arg<File>().FileContent.Bytes;
            });

        var result = await Run(files);

        result.Deferred.Should().Equal(Only(FilingTextDeferral.TextChanged));
        await AssertUntouched(document);
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<FilingTableLossCheck>().SingleAsync()).ReplacedAt.Should().BeNull();
    }

    // A filing that ends the process leaves this behind, goes behind the others and stops at the ceiling.
    [Fact]
    public async Task ReplaceBatch_InterruptedFiling_IsCountedBeforeItStartsAndStopsAtTheCeiling()
    {
        var failing = await Seed(Damaged, d => d.ReportingDate = new DateOnly(2026, 8, 2));
        await Seed(Damaged, d => d.ReportingDate = new DateOnly(2026, 8, 1));
        await Check();
        FilingTableLossCheck during = null;
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<File>())
            .Returns(call =>
            {
                if (call.Arg<File>().Id != failing.ContentId)
                    return call.Arg<File>().FileContent.Bytes;
                using var other = Fixture.CreateDbContext();
                during = other.Set<FilingTableLossCheck>().Single(c => c.DocumentId == failing.Id);
                throw new IOException("The store does not answer.");
            });

        (await Run(files, batchSize: 1))
            .Deferred.Should()
            .Equal(Only(FilingTextDeferral.NotFinished));
        during.RebuildAttempts.Should().Be(1);
        during.Deferral.Should().Be(FilingTextDeferral.NotFinished);

        (await Run(files, batchSize: 1)).Replaced.Should().Be(1);
        await DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ChunkedAt, Now.UtcDateTime));
        for (var attempt = 2; attempt <= FilingTableLossCheck.MaxAttempts; attempt++)
            (await Run(files, batchSize: 1)).Processed.Should().Be(1);
        (await Run(files, batchSize: 1)).Processed.Should().Be(0);

        await using var verify = Fixture.CreateDbContext();
        var check = await verify
            .Set<FilingTableLossCheck>()
            .SingleAsync(c => c.DocumentId == failing.Id);
        check.RebuildAttempts.Should().Be(FilingTableLossCheck.MaxAttempts);
        check.DeferralDetail.Should().Contain("store does not answer");
        check.ReplacedAt.Should().BeNull();
        (await Load(verify, failing.Id)).ContentId.Should().Be(failing.ContentId);
    }

    [Fact]
    public async Task ReplaceBatch_TextAwaitingChunks_WaitsForIt()
    {
        await Seed(Damaged);
        await Seed(Damaged);
        await Check();

        (await Run(batchSize: 1)).Replaced.Should().Be(1);
        // The filing just replaced is not searchable yet.
        var afterReplacement = await Run(batchSize: 1);
        await DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ChunkedAt, Now.UtcDateTime));
        var fresh = await Seed(
            Whole,
            d =>
            {
                d.Items = "5.02";
                d.ChunkedAt = null;
                d.CreationTime = Now.UtcDateTime.AddMinutes(-5);
            }
        );
        var beforeFresh = await Run(batchSize: 1);
        await DbContext
            .Set<Document>()
            .Where(d => d.Id == fresh.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ChunkedAt, Now.UtcDateTime));

        afterReplacement.Yielded.Should().BeTrue();
        afterReplacement.Processed.Should().Be(0);
        beforeFresh.Yielded.Should().BeTrue();
        beforeFresh.Processed.Should().Be(0);
        (await Run(batchSize: 1)).Replaced.Should().Be(1);
    }

    [Fact]
    public async Task CheckBatch_FilingComparedAgain_KeepsTheRecordOfItsReplacementAndDropsTheDeferral()
    {
        var document = await Seed(Damaged);
        await Check();
        await Run();
        await Change(
            document,
            c =>
                c.SetProperty(x => x.DetectorVersion, FilingTableLossDetector.Version - 1)
                    .SetProperty(x => x.Deferral, FilingTextDeferral.ProseLost)
        );
        await DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(s =>
                s.SetProperty(d => d.NormalizedContentVersion, 0)
                    .SetProperty(d => d.ChunkedAt, Now.UtcDateTime)
            );

        (await Check()).Clean.Should().Be(1);

        await using var verify = Fixture.CreateDbContext();
        var check = await verify.Set<FilingTableLossCheck>().SingleAsync();
        check.Outcome.Should().Be(FilingTableLossOutcome.Clean);
        check.ReplacedAt.Should().Be(Now.UtcDateTime);
        check.ReplacedContentId.Should().Be(document.ContentId);
        check.Deferral.Should().BeNull();
    }

    private static Dictionary<FilingTextDeferral, int> Only(FilingTextDeferral deferral) =>
        new() { [deferral] = 1 };

    private async Task AssertUntouched(Document document)
    {
        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(d => d.Id == document.Id);
        saved.ContentId.Should().Be(document.ContentId);
        saved.ChunkedAt.Should().NotBeNull();
        saved.NormalizedContentVersion.Should().Be(0);
        (await verify.Set<Chunk>().CountAsync(c => c.DocumentId == document.Id)).Should().Be(1);
    }

    private Task Change(
        Document document,
        Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<FilingTableLossCheck>> set
    ) =>
        DbContext
            .Set<FilingTableLossCheck>()
            .Where(c => c.DocumentId == document.Id)
            .ExecuteUpdateAsync(set);

    private static Task<Document> Load(EquiblesFinancialDbContext context, Guid id) =>
        context
            .Set<Document>()
            .Include(d => d.Content)
                .ThenInclude(f => f.FileContent)
            .SingleAsync(d => d.Id == id);

    private static string Text(Document document) =>
        Encoding.UTF8.GetString(document.Content.FileContent.Bytes);

    private async Task<FilingTableLossCheckResult> Check()
    {
        await using var context = Fixture.CreateDbContext();
        return await new FilingTableLossCheckService(
            new FilingTableLossCheckRepository(context),
            new DocumentRepository(context),
            new FilingTableLossDetector(Normalizer, Converter),
            Files(context),
            Options.Create(new FilingTableLossCheckOptions()),
            new Clock(Now),
            NullLogger<FilingTableLossCheckService>()
        ).CheckBatch();
    }

    private async Task<FilingTextReplacementResult> Run(
        IFileManager files = null,
        int batchSize = 5,
        ISecDocumentHtmlToMarkdownConverter converter = null
    )
    {
        // A context of its own each time, as each worker cycle has.
        await using var context = Fixture.CreateDbContext();
        converter ??= Converter;
        return await new FilingTextReplacementService(
            new FilingTableLossCheckRepository(context),
            new DocumentRepository(context),
            new FilingTextRebuilder(
                Normalizer,
                converter,
                new FilingTableLossDetector(Normalizer, converter)
            ),
            files ?? Files(context),
            new DocumentPersistenceService(
                new DocumentRepository(context),
                new ChunkRepository(context),
                Files(context),
                new DocumentImageService(
                    new DocumentImageRepository(context),
                    new FileRepository(context),
                    Substitute.For<IBufferedFileWriter>()
                ),
                Substitute.For<IBus>()
            ),
            Options.Create(new FilingTextReplacementOptions { BatchSize = batchSize }),
            new Clock(Now),
            NullLogger<FilingTextReplacementService>()
        ).ReplaceBatch();
    }

    private static FileManager Files(EquiblesFinancialDbContext context) =>
        FileManagerTestFactory.Create(
            new FileRepository(context),
            pendingBlobDeletionRepository: new PendingBlobDeletionRepository(context)
        );

    private async Task<Document> Seed(string text, Action<Document> change = null)
    {
        var document = new Document
        {
            EquityIssuerId = _issuer.Id,
            DocumentType = DocumentType.EightK,
            Items = "2.02,9.01",
            ReportingDate = new DateOnly(2026, 8, 5),
            ReportingForDate = new DateOnly(2026, 8, 5),
            AccessionNumber = Guid.NewGuid().ToString("N")[..20],
            CreationTime = Now.UtcDateTime.AddDays(-30),
            ChunkedAt = Now.UtcDateTime.AddDays(-30),
            NormalizedContentVersion = 0,
            Content = TextFile(Encoding.UTF8.GetBytes(text)),
            AsFiledHtmlContent = TextFile(
                GzipCompressor.Compress(Encoding.UTF8.GetBytes(Original))
            ),
            AsFiledHtmlUncompressedSize = Original.Length,
        };
        change?.Invoke(document);
        DbContext.Set<Document>().Add(document);
        DbContext
            .Set<Chunk>()
            .Add(
                new Chunk
                {
                    DocumentId = document.Id,
                    Index = 0,
                    Content = text,
                    DocumentType = document.DocumentType,
                    Ticker = "FTR",
                    ReportingDate = document.ReportingDate.ToDateTime(
                        TimeOnly.MinValue,
                        DateTimeKind.Utc
                    ),
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return document;
    }

    private static File TextFile(byte[] bytes) =>
        new()
        {
            Name = "filing",
            Extension = "txt",
            ContentType = "text/plain",
            Size = bytes.Length,
            FileContent = new FileContent { Bytes = bytes },
        };

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
