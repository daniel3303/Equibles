using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.BusinessLogic.Tokenization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Pgvector;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The chunk replay over a filed annual report's list of exhibits, seeded as an earlier chunker
/// left it: whole tables run together on one line and a passage that starts inside a tag.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ChunkReplayServiceTests : ParadeDbMcpTestBase
{
    private const int Plenty = 1_000;
    private const string Model = "test-model";

    // To the second, which the database keeps; the processor stamps its rows from the same real clock.
    private static readonly DateTime Now = new(
        DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond,
        DateTimeKind.Utc
    );
    private static readonly DateTime FirstChunkedAt = Now.AddDays(-30);
    private static readonly string Text = System.IO.File.ReadAllText(
        Path.Combine(
            AppContext.BaseDirectory,
            "TestAssets",
            "Sec",
            "annual-report-exhibit-index.txt"
        )
    );
    private static readonly ChunkingStrategy Chunker = new(new TokenCounter());

    private readonly IFileManager _files = Substitute.For<IFileManager>();
    private readonly ILogger<ChunkReplayService> _logger = NullLogger<ChunkReplayService>();
    private readonly ChunkReplayOptions _options = new();
    private readonly EmbeddingConfig _embeddings = new() { Enabled = false };
    private readonly List<IChunkReplayHold> _holds = [];
    private int _seeded;

    public ChunkReplayServiceTests(ParadeDbFixture fixture)
        : base(fixture)
    {
        _files.GetContent(Arg.Any<File>()).Returns(Encoding.UTF8.GetBytes(Text));
    }

    [Fact]
    public async Task Replay_PassagesOfAnEarlierChunker_AreReplacedByTodays()
    {
        var document = await Seed(chunkAttempts: 2);

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Replaced.Should().Equal(document.Id);
        cycle.ReplacedDamaged.Should().Be(1);
        var chunks = await Chunks(document.Id);
        chunks
            .Select(chunk => new ChunkInfo(
                chunk.StartPosition,
                chunk.EndPosition,
                chunk.StartLineNumber,
                chunk.Content
            ))
            .Should()
            .Equal(Chunker.SplitIntoChunks(Text));
        chunks.Select(chunk => chunk.Index).Should().Equal(Enumerable.Range(0, chunks.Count));
        chunks.Should().OnlyContain(chunk => chunk.Ticker == "AUPH");
        chunks
            .Should()
            .OnlyContain(chunk =>
                DateOnly.FromDateTime(chunk.ReportingDate) == document.ReportingDate
            );
        cycle.ChunksWritten.Should().Be(chunks.Count);
        (await DbContext.Set<Embedding>().CountAsync()).Should().Be(0);
    }

    // The keyword alerts, the international instrument reader and the KPI publication read a later
    // ChunkedAt as new text; a pending one hides the document from every reader of finished texts.
    [Fact]
    public async Task Replay_ReplacedDocument_LooksLikeNoNewText()
    {
        var document = await Seed(chunkAttempts: 2);

        await Service().Replay(Plenty, CancellationToken.None);

        var stored = await Reload(document.Id);
        stored.ChunkerVersion.Should().Be(Document.CurrentChunkerVersion);
        stored.ChunkedAt.Should().Be(FirstChunkedAt);
        stored.ChunkAttempts.Should().Be(2);
        stored.CreationTime.Should().Be(document.CreationTime);
        stored.ContentId.Should().Be(document.ContentId);
    }

    [Fact]
    public async Task Replay_PassagesAlreadyTodays_KeepsTheirRowsAndEmbeddings()
    {
        var document = await Seed(passages: Chunker.SplitIntoChunks(Text));
        var before = (await Chunks(document.Id)).Select(chunk => chunk.Id).ToList();

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Identical.Should().Be(1);
        cycle.ChunksWritten.Should().Be(0);
        (await Chunks(document.Id)).Select(chunk => chunk.Id).Should().Equal(before);
        (await DbContext.Set<Embedding>().CountAsync()).Should().Be(before.Count);
        (await Reload(document.Id)).ChunkerVersion.Should().Be(Document.CurrentChunkerVersion);
    }

    // The passages say what the text says and are only cut elsewhere: they keep their rows, the
    // document is not read again, and the setting takes it later.
    [Fact]
    public async Task Replay_OnlyTheCutsDiffer_WaitsUntilTheSettingAdmitsIt()
    {
        var document = await Seed(passages: OtherCuts());
        var before = (await Chunks(document.Id)).Select(chunk => chunk.Id).ToList();

        var first = await Service().Replay(Plenty, CancellationToken.None);
        var second = await Service().Replay(Plenty, CancellationToken.None);

        first.Waiting.Should().Be(1);
        first.ChunksWritten.Should().Be(0);
        second.Compared.Should().Be(0);
        (await Chunks(document.Id)).Select(chunk => chunk.Id).Should().Equal(before);
        (await Reload(document.Id)).ChunkerVersion.Should().Be(Document.OtherCutsChunkerVersion);

        _options.ReplaceOtherCuts = true;
        var admitted = await Service().Replay(Plenty, CancellationToken.None);

        admitted.ReplacedOtherCuts.Should().Be(1);
        (await Reload(document.Id)).ChunkerVersion.Should().Be(Document.CurrentChunkerVersion);
        (await Chunks(document.Id))
            .Select(chunk => chunk.Content)
            .Should()
            .Equal(Chunker.SplitIntoChunks(Text).Select(passage => passage.Content));
    }

    [Fact]
    public async Task Replay_FormOrder_IsWalkedBeforeTheOtherFormsWhateverTheirDates()
    {
        _options.FormOrder = [DocumentType.TwentyF.Value, DocumentType.AnnualReportToHolders.Value];
        var newest = await Seed(new DateOnly(2026, 12, 1), type: DocumentType.EightK);
        var older = await Seed(new DateOnly(2024, 5, 1));
        var newer = await Seed(new DateOnly(2025, 5, 1));
        var oldest = await Seed(new DateOnly(2020, 5, 1), type: DocumentType.TwentyF);

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Replaced.Should().Equal(oldest.Id, newer.Id, older.Id, newest.Id);
    }

    [Fact]
    public async Task Replay_MorePassagesThanACycleCompares_StopsAfterTheDocumentThatPassesTheBound()
    {
        _options.MaxPassagesPerCycle = 1;
        await Seed(new DateOnly(2025, 5, 1), passages: Chunker.SplitIntoChunks(Text));
        await Seed(new DateOnly(2024, 5, 1), passages: Chunker.SplitIntoChunks(Text));

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Identical.Should().Be(1);
        cycle.Hold.Should().Be("passages compared");
    }

    [Fact]
    public async Task Replay_NewPassagesThatMissAStretchOfTheText_AreRefused()
    {
        var document = await Seed();
        var old = (await Chunks(document.Id)).Select(chunk => chunk.Id).ToList();
        var faulty = Substitute.For<IDocumentProcessor>();
        faulty
            .CompareChunks(Arg.Any<Document>(), Arg.Any<IReadOnlyList<ChunkInfo>>())
            .Returns(new ChunkComparison(ChunkDifference.Damaged, OtherCuts(), "A gap."));

        var cycle = await Service(processor: faulty).Replay(Plenty, CancellationToken.None);

        cycle.Refused.Should().Be(1);
        cycle.Replaced.Should().BeEmpty();
        (await Chunks(document.Id)).Select(chunk => chunk.Id).Should().Equal(old);
        (await Reload(document.Id)).ChunkReplayFailedAt.Should().Be(Now);
        Levels().Should().Equal(LogLevel.Error);
    }

    [Fact]
    public async Task Replay_BacklogAlmostAtItsBound_IsPassedByOneDocumentAtMost()
    {
        UseEmbeddings();
        _options.MaxEmbeddingBacklog = 3;
        await Seed(
            new DateOnly(2026, 5, 1),
            passages: Chunker.SplitIntoChunks(Text),
            embedded: false,
            chunksCreatedAt: DateTime.UtcNow
        );
        await Seed(new DateOnly(2025, 5, 1));
        await Seed(new DateOnly(2024, 5, 1));

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Replaced.Should().ContainSingle();
        cycle.Hold.Should().Be("embedding backlog");
    }

    [Fact]
    public async Task Replay_ReaderBetweenRemovalAndCommit_StillFindsTheOldPassages()
    {
        var document = await Seed();
        var old = (await Chunks(document.Id)).Select(chunk => chunk.Id).ToList();
        List<Guid> seen = null;
        var watch = new AfterChunkRemoval(async () =>
        {
            await using var reader = Fixture.CreateDbContext();
            seen = await reader
                .Set<Chunk>()
                .Where(chunk => chunk.DocumentId == document.Id)
                .OrderBy(chunk => chunk.Index)
                .Select(chunk => chunk.Id)
                .ToListAsync();
        });
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(watch)
        );

        await Service(context).Replay(Plenty, CancellationToken.None);

        seen.Should().Equal(old);
        (await Chunks(document.Id)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Replay_TextReplacedWhileItIsCut_LeavesTheDocumentToTheReplacement()
    {
        var document = await Seed();
        var replacement = MakeFile();
        _files
            .GetContent(Arg.Any<File>())
            .Returns(async _ =>
            {
                await using var writer = Fixture.CreateDbContext();
                writer.Set<File>().Add(replacement);
                await writer.SaveChangesAsync();
                await writer
                    .Set<Chunk>()
                    .Where(chunk => chunk.DocumentId == document.Id)
                    .ExecuteDeleteAsync();
                await writer
                    .Set<Document>()
                    .Where(row => row.Id == document.Id)
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(row => row.ContentId, replacement.Id)
                            .SetProperty(row => row.ChunkedAt, (DateTime?)null)
                    );
                return Encoding.UTF8.GetBytes(Text);
            });

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.LeftToOthers.Should().Equal(document.Id);
        cycle.Failed.Should().Be(0);
        (await Chunks(document.Id)).Should().BeEmpty();
        var stored = await Reload(document.Id);
        stored.ChunkedAt.Should().BeNull();
        stored.ContentId.Should().Be(replacement.Id);
        stored.ChunkerVersion.Should().Be(0);
    }

    [Fact]
    public async Task Replay_DocumentHeldByAnotherWriter_BacksOffWithoutWaiting()
    {
        var document = await Seed();
        var old = (await Chunks(document.Id)).Select(chunk => chunk.Id).ToList();
        await using var writer = Fixture.CreateDbContext();
        await using var transaction = await writer.Database.BeginTransactionAsync();
        await writer
            .Set<Document>()
            .Where(row => row.Id == document.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Items, "9.01"));

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        await transaction.RollbackAsync();
        cycle.LeftToOthers.Should().Equal(document.Id);
        (await Chunks(document.Id)).Select(chunk => chunk.Id).Should().Equal(old);
    }

    // The queue claims a document while its chunks are pending and the replay while they are not, each
    // under the row lock: here the queue comes by in the middle of a replacement.
    [Fact]
    public async Task Replay_ChunkQueueRunsDuringAReplacement_GivesTheQueueNothing()
    {
        var document = await Seed();
        bool? queueTookSomething = null;
        var watch = new AfterChunkRemoval(async () =>
        {
            await using var queue = Fixture.CreateDbContext();
            queueTookSomething = await Queue(queue).ChunkDocumentBatch(CancellationToken.None);
            (await new DocumentRepository(queue).GetPendingForUpdate(document.Id))
                .Should()
                .BeNull();
        });
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(watch)
        );

        var cycle = await Service(context).Replay(Plenty, CancellationToken.None);

        queueTookSomething.Should().BeFalse();
        cycle.Replaced.Should().Equal(document.Id);
        (await Chunks(document.Id)).Should().HaveCount(cycle.ChunksWritten);
    }

    // And here the document returns to the queue while the replay cuts its text, and the queue holds
    // it, with its new chunks unsaved to others, when the replay comes to write.
    [Fact]
    public async Task Replay_ChunkQueueHoldsTheDocument_LeavesItToTheQueue()
    {
        var document = await Seed();
        await using var queue = Fixture.CreateDbContext();
        await using var held = await queue.Database.BeginTransactionAsync();
        var reads = 0;
        _files
            .GetContent(Arg.Any<File>())
            .Returns(async _ =>
            {
                if (++reads > 1)
                    return Encoding.UTF8.GetBytes(Text);
                await using (var writer = Fixture.CreateDbContext())
                {
                    await writer
                        .Set<Chunk>()
                        .Where(chunk => chunk.DocumentId == document.Id)
                        .ExecuteDeleteAsync();
                    await writer
                        .Set<Document>()
                        .Where(row => row.Id == document.Id)
                        .ExecuteUpdateAsync(set =>
                            set.SetProperty(row => row.ChunkedAt, (DateTime?)null)
                        );
                }
                var claimed = await new DocumentRepository(queue).GetPendingForUpdate(document.Id);
                await Processor(queue).ProcessDocument(claimed);
                return Encoding.UTF8.GetBytes(Text);
            });

        var cycle = await Service().Replay(Plenty, CancellationToken.None);
        await held.CommitAsync();

        cycle.LeftToOthers.Should().Equal(document.Id);
        cycle.ChunksWritten.Should().Be(0);
        (await Chunks(document.Id))
            .Select(chunk => chunk.Content)
            .Should()
            .Equal(Chunker.SplitIntoChunks(Text).Select(passage => passage.Content));
    }

    // Sections hold positions in the text, which a replay does not change.
    [Fact]
    public async Task Replay_DocumentWithFundSections_KeepsThemAndTheyFindTheNewPassages()
    {
        const string fund = "S000000001";
        var document = await Seed();
        DbContext
            .Set<DocumentFundSeries>()
            .Add(
                new()
                {
                    DocumentId = document.Id,
                    SeriesId = fund,
                    Name = "Growth Fund",
                }
            );
        DbContext
            .Set<DocumentFundSection>()
            .AddRange(
                new()
                {
                    DocumentId = document.Id,
                    SeriesId = fund,
                    StartPosition = 0,
                    EndPosition = 1_000,
                },
                new()
                {
                    DocumentId = document.Id,
                    SeriesId = "S000000002",
                    StartPosition = 1_000,
                    EndPosition = Text.Length,
                }
            );
        await DbContext.SaveChangesAsync();
        var before = await Sections();

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Replaced.Should().Equal(document.Id);
        (await Sections()).Should().HaveCount(2).And.Equal(before);
        (await DbContext.Set<DocumentFundSeries>().CountAsync()).Should().Be(1);
        var firstPassage = (await Chunks(document.Id))[0].Id;
        (
            await DbContext
                .Set<DocumentFundSection>()
                .Where(section => section.SeriesId == fund)
                .SelectMany(section =>
                    section.Document.Chunks.Where(chunk =>
                        section.StartPosition < chunk.EndPosition
                        && section.EndPosition > chunk.StartPosition
                    )
                )
                .Select(chunk => chunk.Id)
                .ToListAsync()
        )
            .Should()
            .Contain(firstPassage);

        Task<List<(Guid, string, int, int)>> Sections() =>
            DbContext
                .Set<DocumentFundSection>()
                .AsNoTracking()
                .OrderBy(section => section.StartPosition)
                .Select(section => new ValueTuple<Guid, string, int, int>(
                    section.Id,
                    section.SeriesId,
                    section.StartPosition,
                    section.EndPosition
                ))
                .ToListAsync();
    }

    [Fact]
    public async Task Replay_ParkedDocument_IsNeverTaken()
    {
        var parked = await Seed(
            pending: true,
            chunkAttempts: Document.MaxChunkAttempts,
            passages: []
        );

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(0);
        (await Reload(parked.Id)).ChunkerVersion.Should().Be(0);
    }

    [Fact]
    public async Task Replay_NewTextWaitsToBeChunked_TakesNothing()
    {
        await Seed();
        await Seed(pending: true, passages: []);

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(0);
        cycle.Hold.Should().Be("new text waits to be chunked");
    }

    [Fact]
    public async Task Replay_DocumentThatFails_KeepsItsPassagesAndLetsTheNextOnesThrough()
    {
        var broken = await Seed(reportingDate: new DateOnly(2026, 5, 1));
        var old = (await Chunks(broken.Id)).Select(chunk => chunk.Id).ToList();
        var sound = await Seed(reportingDate: new DateOnly(2025, 5, 1));
        _files
            .GetContent(Arg.Is<File>(file => file.Id == broken.ContentId))
            .Returns<byte[]>(_ => throw new FileNotFoundException("The stored text is gone."));

        var first = await Service().Replay(Plenty, CancellationToken.None);
        var second = await Service().Replay(Plenty, CancellationToken.None);

        first.Failed.Should().Be(1);
        first.Replaced.Should().Equal(sound.Id);
        second.Compared.Should().Be(0, "a failed document rests before it is tried again");
        (await Chunks(broken.Id)).Select(chunk => chunk.Id).Should().Equal(old);
        var stored = await Reload(broken.Id);
        stored.ChunkerVersion.Should().Be(0);
        stored.ChunkReplayFailedAt.Should().Be(Now);
    }

    [Fact]
    public async Task Replay_FailedDocumentAfterItsRest_IsTriedAgainAndReportedOnce()
    {
        var document = await Seed();
        _files.GetContent(Arg.Any<File>()).Returns<byte[]>(_ => throw new IOException("Down."));
        await Service().Replay(Plenty, CancellationToken.None);
        await DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.ChunkReplayFailedAt, Now.AddDays(-8))
            );

        var again = await Service().Replay(Plenty, CancellationToken.None);

        again.Failed.Should().Be(1);
        Levels().Should().Equal(LogLevel.Error, LogLevel.Warning);

        _files.GetContent(Arg.Any<File>()).Returns(Encoding.UTF8.GetBytes(Text));
        await DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.ChunkReplayFailedAt, Now.AddDays(-8))
            );
        await Service().Replay(Plenty, CancellationToken.None);
        (await Reload(document.Id)).ChunkReplayFailedAt.Should().BeNull();
    }

    [Fact]
    public async Task Replay_TextThatGivesNoPassage_NeverRemovesTheOnesThereAre()
    {
        var document = await Seed();
        _files.GetContent(Arg.Any<File>()).Returns([]);

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Refused.Should().Be(1);
        (await Chunks(document.Id)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Replay_AllowanceUsedUp_StopsAfterTheNewestFiling()
    {
        await Seed(reportingDate: new DateOnly(2024, 5, 1));
        var newest = await Seed(reportingDate: new DateOnly(2026, 5, 1));

        var cycle = await Service().Replay(1, CancellationToken.None);

        cycle.Replaced.Should().Equal(newest.Id);
    }

    [Fact]
    public async Task Replay_HostHoldsIt_TakesNothingAndSaysWhy()
    {
        await Seed();
        var hold = Substitute.For<IChunkReplayHold>();
        hold.Reason(Arg.Any<CancellationToken>()).Returns("a call waits for the card");
        _holds.Add(hold);

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(0);
        cycle.Hold.Should().Be("a call waits for the card");
    }

    [Fact]
    public async Task Replay_ReplacedDocumentsWithoutEmbeddings_BoundHowManyMoreAreTaken()
    {
        UseEmbeddings();
        _options.MaxDocumentsAwaitingEmbedding = 1;
        await Seed(reportingDate: new DateOnly(2026, 5, 1));
        await Seed(reportingDate: new DateOnly(2025, 5, 1));

        var first = await Service().Replay(Plenty, CancellationToken.None);
        var second = await Service().Replay(Plenty, CancellationToken.None);

        first.Replaced.Should().ContainSingle();
        second.Compared.Should().Be(0);
        second.Hold.Should().Be("replaced documents await embeddings");

        await EmbedAll();
        var third = await Service().Replay(Plenty, CancellationToken.None);
        third.Replaced.Should().ContainSingle();
    }

    [Fact]
    public async Task Replay_EmbeddingBacklogAtItsBound_TakesNothing()
    {
        UseEmbeddings();
        _options.MaxEmbeddingBacklog = 2;
        await Seed(embedded: false, chunksCreatedAt: DateTime.UtcNow);

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(0);
        cycle.Hold.Should().Be("embedding backlog");
    }

    [Fact]
    public async Task FindEmbedded_NamesADocumentOnlyOnceEveryPassageHasItsEmbedding()
    {
        var document = await Seed();
        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        (await Service().FindEmbedded(cycle.Replaced, CancellationToken.None)).Should().BeEmpty();

        await EmbedAll();
        (await Service().FindEmbedded(cycle.Replaced, CancellationToken.None))
            .Should()
            .ContainKey(document.Id);
    }

    [Fact]
    public async Task ProcessDocument_PendingDocument_StampsTheChunkerVersionWithItsChunks()
    {
        var pending = await Seed(pending: true, passages: []);
        var tracked = await new DocumentRepository(DbContext).GetPendingForUpdate(pending.Id);

        await Processor(DbContext).ProcessDocument(tracked);

        var stored = await Reload(pending.Id);
        stored.ChunkedAt.Should().NotBeNull();
        stored.ChunkerVersion.Should().Be(Document.CurrentChunkerVersion);
    }

    private void UseEmbeddings()
    {
        _embeddings.Enabled = true;
        _embeddings.BaseUrl = "http://localhost:11434";
        _embeddings.ModelName = Model;
    }

    private ChunkReplayService Service(
        EquiblesFinancialDbContext context = null,
        IDocumentProcessor processor = null
    )
    {
        DbContext.ChangeTracker.Clear();
        context ??= DbContext;
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(new DateTimeOffset(Now));
        return new(
            new DocumentRepository(context),
            new ChunkRepository(context),
            new BackfillStateRepository(context),
            processor ?? Processor(context),
            _holds,
            Options.Create(_options),
            Options.Create(_embeddings),
            clock,
            _logger
        );
    }

    private DocumentManager Queue(EquiblesFinancialDbContext context) =>
        new(
            new DocumentRepository(context),
            new ChunkRepository(context),
            new BackfillStateRepository(context),
            Processor(context),
            Options.Create(_embeddings),
            NullLogger<DocumentManager>()
        );

    private DocumentProcessor Processor(EquiblesFinancialDbContext context) =>
        new(
            new ChunkRepository(context),
            new EmbeddingRepository(context),
            Substitute.For<IEmbeddingClient>(),
            Chunker,
            Options.Create(_embeddings),
            _files,
            NullLogger<DocumentProcessor>()
        );

    // A document as an earlier chunker left it, embedded: all white space, line breaks included,
    // collapsed, and the second passage cut inside a tag.
    private async Task<Document> Seed(
        DateOnly? reportingDate = null,
        bool pending = false,
        int chunkAttempts = 0,
        List<ChunkInfo> passages = null,
        bool embedded = true,
        DateTime? chunksCreatedAt = null,
        DocumentType type = null
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: _seeded == 0 ? "AUPH" : $"AUPH{_seeded}",
            Name: "Aurinia Pharmaceuticals Inc."
        );
        _seeded++;
        var file = MakeFile();
        var document = new Document
        {
            EquityIssuerId = issuer.Id,
            ContentId = file.Id,
            DocumentType = type ?? DocumentType.AnnualReportToHolders,
            ReportingDate = reportingDate ?? new DateOnly(2024, 5, 3),
            ReportingForDate = new DateOnly(2023, 12, 31),
            LineCount = Text.Count(character => character == '\n') + 1,
            SourceUrl = "https://example.test/filing",
            CreationTime = FirstChunkedAt.AddMinutes(-1),
            ChunkedAt = pending ? null : FirstChunkedAt,
            ChunkAttempts = chunkAttempts,
        };
        passages ??=
        [
            new(0, 2958, 1, Regex.Replace(Chunker.CleanText(Text[..2958]), @"\s+", " ")),
            new(2675, Text.Length, 23, Chunker.CleanText(Text[2675..])),
        ];
        var chunks = passages
            .Select(
                (passage, index) =>
                    new Chunk
                    {
                        DocumentId = document.Id,
                        Index = index,
                        StartPosition = passage.StartPosition,
                        EndPosition = passage.EndPosition,
                        StartLineNumber = passage.StartLineNumber,
                        Content = passage.Content,
                        DocumentType = document.DocumentType,
                        Ticker = "AUPH",
                        ReportingDate = document.ReportingDate.ToDateTime(
                            TimeOnly.MinValue,
                            DateTimeKind.Utc
                        ),
                        CreationTime = chunksCreatedAt ?? FirstChunkedAt.AddSeconds(-1),
                    }
            )
            .ToList();
        DbContext.Set<EquityIssuer>().Add(issuer);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        DbContext.Set<Chunk>().AddRange(chunks);
        if (embedded)
            DbContext.Set<Embedding>().AddRange(chunks.Select(chunk => MakeEmbedding(chunk.Id)));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return document;
    }

    // Two passages cut in the prose before the table, unlike today's, each true to its stretch.
    private static List<ChunkInfo> OtherCuts() =>
        [
            new(0, 300, 1, Chunker.CleanText(Text[..300])),
            new(
                200,
                Text.Length,
                Text[..200].Count(character => character == '\n') + 1,
                Chunker.CleanText(Text[200..])
            ),
        ];

    private async Task EmbedAll()
    {
        var chunks = await DbContext
            .Set<Chunk>()
            .Where(chunk => !chunk.Embeddings.Any())
            .Select(chunk => chunk.Id)
            .ToListAsync();
        DbContext.Set<Embedding>().AddRange(chunks.Select(MakeEmbedding));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private Task<List<Chunk>> Chunks(Guid documentId) =>
        DbContext
            .Set<Chunk>()
            .AsNoTracking()
            .Where(chunk => chunk.DocumentId == documentId)
            .OrderBy(chunk => chunk.Index)
            .ToListAsync();

    private Task<Document> Reload(Guid documentId) =>
        DbContext.Set<Document>().AsNoTracking().SingleAsync(row => row.Id == documentId);

    private List<LogLevel> Levels() =>
        _logger
            .ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => (LogLevel)call.GetArguments()[0])
            .ToList();

    private static Embedding MakeEmbedding(Guid chunkId) =>
        new()
        {
            ChunkId = chunkId,
            Model = Model,
            Vector = new Vector(new float[] { 0.1f, 0.2f, 0.3f }),
            VectorDimension = 3,
        };

    private static File MakeFile() =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "annual-report",
            Extension = "txt",
            ContentType = "text/plain",
            Size = Encoding.UTF8.GetByteCount(Text),
            FileContent = new FileContent { Bytes = Encoding.UTF8.GetBytes(Text) },
        };

    private sealed class AfterChunkRemoval(Func<Task> read) : DbCommandInterceptor
    {
        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("DELETE FROM \"Chunk\"", StringComparison.Ordinal))
                await read();
            return result;
        }
    }
}
