using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.BusinessLogic.TableLoss;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class FilingTableLossCheckServiceTests : ParadeDbMcpTestBase
{
    private const string Original = """
        <section data-asfiled-type="EX-99.1">
        <table>
          <tr><td></td><td>June 30, 2026</td><td>December 31, 2025</td></tr>
          <tr><td>Cash</td><td>1,250</td><td>1,100</td></tr>
          <tr><td>Goodwill</td><td>28,772</td><td>28,772</td></tr>
        </table>
        </section>
        """;

    private const string Whole = """
        |  | June 30, 2026 | December 31, 2025 |
        | --- | --- | --- |
        | Cash | 1,250 | 1,100 |
        | Goodwill | 28,772 | 28,772 |
        """;

    private static readonly string Damaged = Whole.Replace("| 1,250 |", "|  |");
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private EquityIssuer _issuer;

    public FilingTableLossCheckServiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "TLC",
            Name: "Table Loss Check",
            Cik: "0000000001"
        );
        DbContext.Set<EquityIssuer>().Add(_issuer);
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task CheckBatch_RecordsEachFilingOnceAndChangesNoDocument()
    {
        var clean = await Seed(Whole);
        var damaged = await Seed(Damaged);

        var first = await Run();
        var second = await Run();

        first.Clean.Should().Be(1);
        first.Damaged.Should().Be(1);
        second.Checked.Should().Be(0);

        await using var verify = Fixture.CreateDbContext();
        var check = await verify
            .Set<FilingTableLossCheck>()
            .SingleAsync(c => c.DocumentId == damaged.Id);
        check.Outcome.Should().Be(FilingTableLossOutcome.Damaged);
        check.DetectorVersion.Should().Be(FilingTableLossDetector.Version);
        check.ContentId.Should().Be(damaged.ContentId);
        check.OriginalContentId.Should().Be(damaged.AsFiledHtmlContentId.Value);
        check.LostFigures.Should().Be(1);
        check.Findings.Should().Contain("FiguresLost").And.Contain("Cash").And.Contain("1250");
        (await verify.Set<FilingTableLossCheck>().SingleAsync(c => c.DocumentId == clean.Id))
            .Findings.Should()
            .BeNull();

        var stored = await verify.Set<Document>().SingleAsync(d => d.Id == damaged.Id);
        stored.ContentId.Should().Be(damaged.ContentId);
        stored.ChunkedAt.Should().BeCloseTo(damaged.ChunkedAt.Value, TimeSpan.FromMilliseconds(1));
        stored.NormalizedContentVersion.Should().Be(0);
    }

    [Fact]
    public async Task CheckBatch_TakesOnlyEarningsReleasesOfTheFirstTextWithAnOriginal()
    {
        await Seed(Damaged, d => d.Items = "5.02,9.01");
        await Seed(Damaged, d => d.DocumentType = DocumentType.TenQ);
        await Seed(Damaged, d => d.ReportingDate = new DateOnly(2024, 11, 30));
        await Seed(Damaged, d => d.NormalizedContentVersion = Document.FirstContentBuilderVersion);
        await Seed(Damaged, d => d.AsFiledHtmlContent = null);

        (await Run()).Checked.Should().Be(0);
    }

    [Fact]
    public async Task CheckBatch_TextReplacedOrCheckedByAnOlderDetector_IsComparedAgain()
    {
        var replaced = await Seed(Whole);
        var older = await Seed(Whole);
        await Run();
        await DbContext
            .Set<FilingTableLossCheck>()
            .Where(c => c.DocumentId == older.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DetectorVersion, 0));
        var file = TextFile(Encoding.UTF8.GetBytes(Damaged));
        DbContext.Add(file);
        await DbContext.SaveChangesAsync();
        await DbContext
            .Set<Document>()
            .Where(d => d.Id == replaced.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ContentId, file.Id));

        var result = await Run();

        result.Clean.Should().Be(1);
        result.Damaged.Should().Be(1);
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<FilingTableLossCheck>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task CheckBatch_OriginalReplaced_IsComparedAgain()
    {
        var document = await Seed(Whole);
        await Run();
        var page = TextFile(
            GzipCompressor.Compress(Encoding.UTF8.GetBytes(Original.Replace("1,250", "1,260")))
        );
        DbContext.Add(page);
        await DbContext.SaveChangesAsync();
        await DbContext
            .Set<Document>()
            .Where(d => d.Id == document.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.AsFiledHtmlContentId, page.Id));

        (await Run()).Damaged.Should().Be(1);

        await using var verify = Fixture.CreateDbContext();
        var check = await verify.Set<FilingTableLossCheck>().SingleAsync();
        check.OriginalContentId.Should().Be(page.Id);
        check.LostFigures.Should().Be(1);
        check.StoredOnlyFigures.Should().Be(1);
    }

    // A filing that ends the process leaves this behind, and is not the first of the next batch.
    [Fact]
    public async Task CheckBatch_TryIsRecordedBeforeTheComparison()
    {
        await Seed(Whole);
        FilingTableLossCheck during = null;
        var files = FileManagerFailingFor(Guid.Empty);
        files
            .When(f => f.GetContent(Arg.Any<File>()))
            .Do(_ =>
            {
                using var other = Fixture.CreateDbContext();
                during ??= other.Set<FilingTableLossCheck>().Single();
            });

        (await Run(files)).Clean.Should().Be(1);

        during.Outcome.Should().Be(FilingTableLossOutcome.NotCompared);
        during.Attempts.Should().Be(1);
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<FilingTableLossCheck>().SingleAsync()).Attempts.Should().Be(0);
    }

    [Fact]
    public async Task CheckBatch_FreshFilingAwaitingChunks_WaitsForIt()
    {
        await Seed(Damaged);
        var fresh = await Seed(
            Whole,
            d =>
            {
                d.Items = "5.02";
                d.ChunkedAt = null;
                d.CreationTime = Now.UtcDateTime.AddMinutes(-5);
            }
        );

        var waiting = await Run();
        await DbContext
            .Set<Document>()
            .Where(d => d.Id == fresh.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ChunkedAt, Now.UtcDateTime));
        var after = await Run();

        waiting.Yielded.Should().BeTrue();
        waiting.Checked.Should().Be(0);
        after.Damaged.Should().Be(1);
    }

    [Fact]
    public async Task CheckBatch_UnreadableFiling_GoesBehindTheOthersAndStopsAtTheCeiling()
    {
        var unreadable = await Seed(Whole, d => d.ReportingDate = new DateOnly(2026, 8, 2));
        await Seed(Damaged, d => d.ReportingDate = new DateOnly(2026, 8, 1));
        var files = FileManagerFailingFor(unreadable.ContentId);

        // One filing a batch: the newest fails first, and must not hold the next batch.
        (await Run(files, batchSize: 1))
            .NotCompared.Should()
            .Be(1);
        (await Run(files, batchSize: 1)).Damaged.Should().Be(1);
        for (var attempt = 2; attempt <= FilingTableLossCheck.MaxAttempts; attempt++)
            (await Run(files, batchSize: 1)).NotCompared.Should().Be(1);
        (await Run(files, batchSize: 1)).Checked.Should().Be(0);

        await using var verify = Fixture.CreateDbContext();
        var check = await verify
            .Set<FilingTableLossCheck>()
            .SingleAsync(c => c.DocumentId == unreadable.Id);
        check.Outcome.Should().Be(FilingTableLossOutcome.NotCompared);
        check.Attempts.Should().Be(FilingTableLossCheck.MaxAttempts);
        check.Reason.Should().Contain("store does not answer");
    }

    [Fact]
    public async Task CheckBatch_OriginalOverTheSizeLimit_IsNotReadUntilTheLimitAdmitsIt()
    {
        await Seed(Whole, d => d.AsFiledHtmlUncompressedSize = 2_000);
        var files = Substitute.For<IFileManager>();

        (await Run(files, maxOriginalBytes: 1_000)).NotCompared.Should().Be(1);
        (await Run(files, maxOriginalBytes: 1_000)).Checked.Should().Be(0);

        await files.DidNotReceive().GetContent(Arg.Any<File>());
        (await Run(maxOriginalBytes: 2_000)).Clean.Should().Be(1);
        (await Run(maxOriginalBytes: 2_000)).Checked.Should().Be(0);
    }

    private async Task<FilingTableLossCheckResult> Run(
        IFileManager files = null,
        int batchSize = 20,
        long maxOriginalBytes = 16 * 1024 * 1024
    )
    {
        // A context of its own each time, as each worker cycle has.
        await using var context = Fixture.CreateDbContext();
        return await new FilingTableLossCheckService(
            new FilingTableLossCheckRepository(context),
            new DocumentRepository(context),
            new FilingTableLossDetector(
                new SecDocumentHtmlNormalizer(),
                new SecDocumentHtmlToMarkdownConverter()
            ),
            files ?? FileManagerFailingFor(Guid.Empty),
            Options.Create(
                new FilingTableLossCheckOptions
                {
                    BatchSize = batchSize,
                    MaxOriginalBytes = maxOriginalBytes,
                }
            ),
            new Clock(Now),
            NullLogger<FilingTableLossCheckService>()
        ).CheckBatch();
    }

    private static IFileManager FileManagerFailingFor(Guid fileId)
    {
        var files = Substitute.For<IFileManager>();
        files
            .GetContent(Arg.Any<File>())
            .Returns(call =>
                call.Arg<File>().Id == fileId
                    ? throw new IOException("The store does not answer.")
                    : call.Arg<File>().FileContent.Bytes
            );
        return files;
    }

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
