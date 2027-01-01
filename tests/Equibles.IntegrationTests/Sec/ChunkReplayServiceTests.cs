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
using Equibles.Sec.Repositories.Models;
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
    private readonly EmbeddingConfig _embeddings = new()
    {
        Enabled = true,
        BaseUrl = "http://localhost:11434",
        ModelName = Model,
    };
    private readonly List<IChunkReplayHold> _holds = [];
    private DateTime _now = Now;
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

    // New passages are not a new text: what two copies of a European report were linked by stays.
    [Fact]
    public async Task Replay_LinkedEuropeanReports_ReplacesThePassagesOfBothAndKeepsTheLink()
    {
        var standing = await Seed(type: DocumentType.EsefAnnualReport);
        var copy = await Seed(type: DocumentType.EsefAnnualReport);
        await DbContext
            .Set<Document>()
            .Where(row => row.Id == copy.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.EquityIssuerId, standing.EquityIssuerId)
            );
        DbContext.Add(
            new RepeatedReport { DocumentId = copy.Id, StandingDocumentId = standing.Id }
        );
        await DbContext.SaveChangesAsync();
        var reports = new RepeatedReportRepository(DbContext);
        var key = new ReportKey(
            standing.EquityIssuerId,
            DocumentType.EsefAnnualReport,
            standing.ReportingForDate
        );
        var copies = await reports.GetCopies(key).OrderBy(row => row.DocumentId).ToListAsync();
        var links = await reports.GetLinks(reports.GetAll()).ToListAsync();

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Replaced.Should().BeEquivalentTo([standing.Id, copy.Id]);
        links.Should().ContainSingle().Which.Valid.Should().BeTrue();
        (await reports.GetLinks(reports.GetAll()).ToListAsync()).Should().Equal(links);
        copies.Should().HaveCount(2);
        (await reports.GetCopies(key).OrderBy(row => row.DocumentId).ToListAsync())
            .Should()
            .Equal(copies);
    }

    // A host took the passages of a text that must no longer be found and kept ChunkedAt, so that
    // nothing cuts it again.
    [Fact]
    public async Task Replay_ChunkedDocumentWithoutPassages_GetsNoneAndIsNotLookedAtAgain()
    {
        var document = await Seed(passages: []);
        await DbContext
            .Set<Document>()
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.ChunkReplayFailedAt, Now.AddDays(-8))
            );

        var cycle = await Service().Replay(Plenty, CancellationToken.None);
        var next = await Service().Replay(Plenty, CancellationToken.None);

        cycle.WithoutPassages.Should().Be(1);
        cycle.Compared.Should().Be(0);
        next.WithoutPassages.Should().Be(0);
        (await Chunks(document.Id)).Should().BeEmpty();
        var stored = await Reload(document.Id);
        stored.ChunkerVersion.Should().Be(Document.CurrentChunkerVersion);
        stored.ChunkedAt.Should().Be(FirstChunkedAt);
        stored.ChunkReplayFailedAt.Should().BeNull();
        stored.ChunkReplayAwaitingEmbeddingAt.Should().BeNull();
    }

    // The removal commits after the passages were read and compared, just before the claim.
    [Fact]
    public async Task Replay_PassagesRemovedBeforeTheClaim_AreNotGivenBack()
    {
        var document = await Seed();
        var watch = new BeforeClaim(() => RemovePassages(document.Id));
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(watch)
        );

        var cycle = await Service(context).Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(1);
        cycle.WithoutPassages.Should().Be(1);
        cycle.ChunksWritten.Should().Be(0);
        (await Chunks(document.Id)).Should().BeEmpty();
        var stored = await Reload(document.Id);
        stored.ChunkerVersion.Should().Be(Document.CurrentChunkerVersion);
        stored.ChunkReplayAwaitingEmbeddingAt.Should().BeNull();
    }

    // A host may take away only some of them, or be halfway through taking all.
    [Fact]
    public async Task Replay_OnePassageRemovedBeforeTheClaim_IsNotGivenBack()
    {
        var document = await Seed();
        var kept = (await Chunks(document.Id))[0].Id;
        var watch = new BeforeClaim(() => RemovePassages(document.Id, from: 1));
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(watch)
        );

        var cycle = await Service(context).Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(1);
        cycle.LeftToOthers.Should().Equal(document.Id);
        cycle.ChunksWritten.Should().Be(0);
        (await Chunks(document.Id)).Select(chunk => chunk.Id).Should().Equal(kept);
        var stored = await Reload(document.Id);
        stored.ChunkerVersion.Should().Be(0);
        stored.ChunkReplayAwaitingEmbeddingAt.Should().BeNull();
    }

    // The removal has not committed when the replay claims the document, so the passage still reads
    // as stored.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Replay_PassagesBeingRemovedAtTheClaim_AreLeftToTheRemoval(int from)
    {
        var document = await Seed();
        await using var remover = Fixture.CreateDbContext();
        await using var removal = await remover.Database.BeginTransactionAsync();
        var watch = new BeforeClaim(() => RemovePassages(document.Id, from, remover));
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(watch)
        );
        using var patience = new CancellationTokenSource(TimeSpan.FromMinutes(1));

        var cycle = await Service(context).Replay(Plenty, patience.Token);
        await removal.CommitAsync();

        cycle.LeftToOthers.Should().Equal(document.Id);
        cycle.ChunksWritten.Should().Be(0);
        cycle.WithoutPassages.Should().Be(0);
        (await Chunks(document.Id)).Should().HaveCount(from);
        (await Reload(document.Id)).ChunkerVersion.Should().Be(0);
    }

    // The embedding lane's walk may pass a chunk it could not embed; the document still waits.
    [Fact]
    public async Task Replay_EmbeddingWalkPassedAnUnembeddedPassage_StillCountsItsDocument()
    {
        _options.MaxDocumentsAwaitingEmbedding = 1;
        var first = await Seed(new DateOnly(2026, 5, 1));
        var second = await Seed(new DateOnly(2025, 5, 1));
        await Service().Replay(Plenty, CancellationToken.None);
        DbContext
            .Set<BackfillState>()
            .Add(
                new()
                {
                    Name = DocumentManager.EmbeddingCursorName,
                    Floor = DateTime.UtcNow.AddHours(1),
                }
            );
        await DbContext.SaveChangesAsync();
        var chunks = await Chunks(first.Id);
        chunks.Should().HaveCountGreaterThan(1);
        DbContext.Set<Embedding>().AddRange(chunks.Skip(1).Select(c => MakeEmbedding(c.Id)));
        await DbContext.SaveChangesAsync();

        var held = await Service().Replay(Plenty, CancellationToken.None);

        held.Hold.Should().Be("replaced documents await embeddings");
        held.AwaitingEmbedding.Should().Be(1);

        await EmbedAll();
        var freed = await Service().Replay(Plenty, CancellationToken.None);
        freed.Replaced.Should().Equal(second.Id);
        (await Reload(first.Id)).ChunkReplayAwaitingEmbeddingAt.Should().BeNull();
    }

    [Fact]
    public async Task Replay_ArchiveDocument_IsCountedUntilItIsEmbedded()
    {
        _options.MaxDocumentsAwaitingEmbedding = 1;
        var archived = await Seed(new DateOnly(2026, 5, 1));
        DbContext
            .Set<SecArchiveDocument>()
            .Add(
                new()
                {
                    DocumentId = archived.Id,
                    AccessionNumber = "0001600620-26-000001",
                    FilerCik = "0001600620",
                    Form = "ARS",
                    FilingDate = archived.ReportingDate,
                }
            );
        await DbContext.SaveChangesAsync();
        var live = await Seed(new DateOnly(2025, 5, 1));

        var first = await Service().Replay(Plenty, CancellationToken.None);
        var held = await Service().Replay(Plenty, CancellationToken.None);

        first.Replaced.Should().Equal(archived.Id);
        held.Hold.Should().Be("replaced documents await embeddings");

        await EmbedAll();
        (await Service().Replay(Plenty, CancellationToken.None)).Replaced.Should().Equal(live.Id);
    }

    [Fact]
    public async Task Replay_AfterARestartAndManyDays_StillHonoursTheStoredCount()
    {
        _options.MaxDocumentsAwaitingEmbedding = 1;
        var waiting = await Seed(new DateOnly(2026, 5, 1));
        await Seed(new DateOnly(2025, 5, 1));
        await Service().Replay(Plenty, CancellationToken.None);
        _now = Now.AddDays(30);
        await using var restarted = Fixture.CreateDbContext();

        var cycle = await Service(restarted).Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(0);
        cycle.Hold.Should().Be("replaced documents await embeddings");
        cycle.OldestAwaitingSince.Should().Be(Now);
        (await Reload(waiting.Id)).ChunkReplayAwaitingEmbeddingAt.Should().Be(Now);
    }

    [Fact]
    public async Task Replay_ReplacementRolledBack_LeavesNoMark()
    {
        var document = await Seed();
        var old = (await Chunks(document.Id)).Select(chunk => chunk.Id).ToList();
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(new CommitRefused())
        );

        var cycle = await Service(context).Replay(Plenty, CancellationToken.None);

        cycle.Hold.Should().Be("the outcome of a commit is unknown");
        cycle.AwaitingEmbedding.Should().Be(0);
        (await Chunks(document.Id)).Select(chunk => chunk.Id).Should().Equal(old);
        var stored = await Reload(document.Id);
        stored.ChunkReplayAwaitingEmbeddingAt.Should().BeNull();
        stored.ChunkReplayFailedAt.Should().BeNull();
        stored.ChunkerVersion.Should().Be(0);
        (await Service().Replay(Plenty, CancellationToken.None))
            .Replaced.Should()
            .Equal(document.Id);
    }

    // The server commits the replacement that takes the last place and the answer is lost.
    [Fact]
    public async Task Replay_CommitWhoseAnswerIsLost_EndsTheCycleAndCountsInTheNext()
    {
        _options.MaxDocumentsAwaitingEmbedding = 2;
        await Seed(new DateOnly(2026, 5, 1));
        (await Service().Replay(1, CancellationToken.None)).Replaced.Should().ContainSingle();
        _now = Now.AddHours(1);
        var last = await Seed(new DateOnly(2025, 5, 1));
        var beyond = await Seed(new DateOnly(2024, 5, 1));
        await using var context = Fixture.CreateDbContext(options =>
            options.AddInterceptors(new CommitAnswerLost())
        );

        var cycle = await Service(context).Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(1);
        cycle.Failed.Should().Be(0);
        cycle.Hold.Should().Be("the outcome of a commit is unknown");
        var written = await Reload(last.Id);
        written.ChunkerVersion.Should().Be(Document.CurrentChunkerVersion);
        written.ChunkReplayAwaitingEmbeddingAt.Should().Be(_now);
        written.ChunkReplayFailedAt.Should().BeNull();
        var untouched = await Reload(beyond.Id);
        untouched.ChunkerVersion.Should().Be(0);
        untouched.ChunkReplayFailedAt.Should().BeNull();

        var next = await Service().Replay(Plenty, CancellationToken.None);
        next.AwaitingEmbedding.Should().Be(2);
        next.Compared.Should().Be(0);
        next.Hold.Should().Be("replaced documents await embeddings");
        next.OldestAwaitingSince.Should().Be(Now);

        await EmbedAll();
        (await Service().Replay(Plenty, CancellationToken.None)).Replaced.Should().Equal(beyond.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_HostHoldThatCannotAnswer_WritesNothingAndFailsNoDocument(
        bool duringTheCycle
    )
    {
        var document = await Seed();
        var old = (await Chunks(document.Id)).Select(chunk => chunk.Id).ToList();
        var broken = !duringTheCycle;
        var hold = Substitute.For<IChunkReplayHold>();
        hold.Reason(Arg.Any<CancellationToken>())
            .Returns(_ => broken ? throw new IOException("Down.") : (string)null);
        _holds.Add(hold);
        _files
            .GetContent(Arg.Any<File>())
            .Returns(_ =>
            {
                broken = true;
                return Encoding.UTF8.GetBytes(Text);
            });

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(duringTheCycle ? 1 : 0);
        cycle.Failed.Should().Be(0);
        cycle.Hold.Should().Be("a host hold could not answer");
        Levels().Should().Equal(LogLevel.Error);
        (await Chunks(document.Id)).Select(chunk => chunk.Id).Should().Equal(old);
        (await Reload(document.Id)).ChunkReplayFailedAt.Should().BeNull();

        _holds.Clear();
        (await Service().Replay(Plenty, CancellationToken.None))
            .Replaced.Should()
            .Equal(document.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_ReplacedDocumentResetByAnotherWriter_NoLongerCounts(bool newText)
    {
        var document = await Seed();
        await Service().Replay(Plenty, CancellationToken.None);
        (await Reload(document.Id)).ChunkReplayAwaitingEmbeddingAt.Should().Be(Now);
        DbContext.ChangeTracker.Clear();
        var tracked = await new DocumentRepository(DbContext).Get(document.Id);
        _files
            .SaveInternalFile(
                Arg.Any<byte[]>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            )
            .Returns(_ =>
            {
                var file = MakeFile();
                DbContext.Set<File>().Add(file);
                return file;
            });
        var persistence = new DocumentPersistenceService(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            _files,
            null,
            null
        );

        if (newText)
            await persistence.ReplaceContent(tracked, Encoding.UTF8.GetBytes(Text));
        else
            await persistence.ResetChunks(tracked);

        var stored = await Reload(document.Id);
        stored.ChunkReplayAwaitingEmbeddingAt.Should().BeNull();
        stored.ChunkedAt.Should().BeNull();
    }

    // A mark that a reset of an older release left, or a removal that knows nothing of it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_MarkedDocumentThatLostItsPassagesOrWaitsToBeChunked_IsUnmarked(
        bool pending
    )
    {
        var document = await Seed();
        await Service().Replay(Plenty, CancellationToken.None);
        if (pending)
            await DbContext
                .Set<Document>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ChunkedAt, (DateTime?)null));
        else
            await RemovePassages(document.Id);

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.AwaitingEmbedding.Should().Be(0);
        (await Reload(document.Id)).ChunkReplayAwaitingEmbeddingAt.Should().BeNull();
    }

    [Fact]
    public async Task Replay_NoEmbeddingServerAndNoStoredEmbedding_RunsWithoutMarksOrTheirBound()
    {
        _embeddings.Enabled = false;
        _options.MaxDocumentsAwaitingEmbedding = 1;
        var newer = await Seed(new DateOnly(2026, 5, 1), embedded: false);
        var older = await Seed(new DateOnly(2025, 5, 1), embedded: false);

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Replaced.Should().Equal(newer.Id, older.Id);
        cycle.AwaitingEmbedding.Should().Be(0);
        (await Reload(newer.Id)).ChunkReplayAwaitingEmbeddingAt.Should().BeNull();

        var spare = await Seed(new DateOnly(2024, 5, 1), embedded: false);
        await Seed(new DateOnly(2023, 5, 1), embedded: false);
        (await Service().Replay(1, CancellationToken.None)).Replaced.Should().Equal(spare.Id);
    }

    [Fact]
    public async Task Replay_NoEmbeddingServerButStoredEmbeddings_TakesNothing()
    {
        _embeddings.Enabled = false;
        await Seed();

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(0);
        cycle.Hold.Should().Be("stored embeddings could not be made again");
    }

    // The hold begins to answer while the first document is compared.
    [Fact]
    public async Task Replay_HostHoldsItDuringTheCycle_WritesNothingMore()
    {
        var document = await Seed(new DateOnly(2026, 5, 1));
        await Seed(new DateOnly(2025, 5, 1));
        var old = (await Chunks(document.Id)).Select(chunk => chunk.Id).ToList();
        string reason = null;
        var hold = Substitute.For<IChunkReplayHold>();
        hold.Reason(Arg.Any<CancellationToken>()).Returns(_ => reason);
        _holds.Add(hold);
        _files
            .GetContent(Arg.Any<File>())
            .Returns(_ =>
            {
                reason = "a call waits for the card";
                return Encoding.UTF8.GetBytes(Text);
            });

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Compared.Should().Be(1);
        cycle.Hold.Should().Be("a call waits for the card");
        cycle.Replaced.Should().BeEmpty();
        (await Chunks(document.Id)).Select(chunk => chunk.Id).Should().Equal(old);
        (await Reload(document.Id)).ChunkerVersion.Should().Be(0);

        reason = null;
        _files.GetContent(Arg.Any<File>()).Returns(Encoding.UTF8.GetBytes(Text));
        (await Service().Replay(Plenty, CancellationToken.None)).Replaced.Should().HaveCount(2);
    }

    // It would only stamp, which takes nothing a host holds back for.
    [Fact]
    public async Task Replay_HostHoldsItDuringTheCycle_StillStampsAnIdenticalDocument()
    {
        await Seed(passages: Chunker.SplitIntoChunks(Text));
        string reason = null;
        var hold = Substitute.For<IChunkReplayHold>();
        hold.Reason(Arg.Any<CancellationToken>()).Returns(_ => reason);
        _holds.Add(hold);
        _files
            .GetContent(Arg.Any<File>())
            .Returns(_ =>
            {
                reason = "a call waits for the card";
                return Encoding.UTF8.GetBytes(Text);
            });

        var cycle = await Service().Replay(Plenty, CancellationToken.None);

        cycle.Identical.Should().Be(1);
        cycle.Hold.Should().BeNull();
    }

    private ChunkReplayService Service(
        EquiblesFinancialDbContext context = null,
        IDocumentProcessor processor = null
    )
    {
        DbContext.ChangeTracker.Clear();
        context ??= DbContext;
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(new DateTimeOffset(_now));
        return new(
            new DocumentRepository(context),
            new ChunkRepository(context),
            new EmbeddingRepository(context),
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

    private async Task RemovePassages(
        Guid documentId,
        int from = 0,
        EquiblesFinancialDbContext remover = null
    )
    {
        await using var writer = remover == null ? Fixture.CreateDbContext() : null;
        await (remover ?? writer)
            .Set<Chunk>()
            .Where(chunk => chunk.DocumentId == documentId && chunk.Index >= from)
            .ExecuteDeleteAsync();
    }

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

    // Runs once, before the statement that claims a document for its replacement is sent.
    private sealed class BeforeClaim(Func<Task> write) : DbCommandInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                !_done
                && command.CommandText.Contains("\"ChunkerVersion\" <", StringComparison.Ordinal)
                && command.CommandText.Contains("SKIP LOCKED", StringComparison.Ordinal)
            )
            {
                _done = true;
                await write();
            }
            return result;
        }
    }

    private sealed class CommitAnswerLost : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => throw new IOException("The connection is gone.");
    }

    private sealed class CommitRefused : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) => throw new IOException("The connection is gone.");
    }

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
