using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Pgvector;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The unit-tier <c>DocumentManagerTests</c> in <c>Equibles.UnitTests.Sec</c> explicitly
/// leaves <see cref="DocumentManager.ChunkDocumentBatch"/> uncovered (see its XML doc):
/// uses a filtered PostgreSQL index over <see cref="Document.ChunkedAt"/>. These tests pin the
/// production filter and the compatibility drain for rows created before that marker existed,
/// which looks only at the documents of the current batch.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class DocumentManagerTests : ParadeDbMcpTestBase
{
    private readonly IDocumentProcessor _processor = Substitute.For<IDocumentProcessor>();

    public DocumentManagerTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task ChunkDocumentBatch_PendingDocuments_PassesOnlyContent_ChunklessDocumentsToProcessor()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );

        // Pending: has Content, no Chunks — must be picked up.
        var pendingFile = MakeFile();
        var pendingDoc = MakeDocument(
            stock,
            pendingFile,
            contentId: pendingFile.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );

        // Already chunked: has a completion marker and must be excluded by the partial queue
        // predicate even though its historical chunk rows also remain present.
        var chunkedFile = MakeFile();
        var chunkedDoc = MakeDocument(
            stock,
            chunkedFile,
            contentId: chunkedFile.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-10)
        );
        chunkedDoc.ChunkedAt = DateTime.UtcNow.AddMinutes(-9);
        var existingChunk = new Chunk
        {
            Id = Guid.NewGuid(),
            DocumentId = chunkedDoc.Id,
            Content = "already chunked content",
            Index = 0,
            StartPosition = 0,
            EndPosition = 10,
            StartLineNumber = 1,
            DocumentType = chunkedDoc.DocumentType,
            Ticker = "AAPL",
            ReportingDate = chunkedDoc.ReportingDate.ToDateTime(
                TimeOnly.MinValue,
                DateTimeKind.Utc
            ),
        };

        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().AddRange(pendingFile, chunkedFile);
        DbContext.Set<Document>().AddRange(pendingDoc, chunkedDoc);
        DbContext.Set<Chunk>().Add(existingChunk);
        await DbContext.SaveChangesAsync();
        // Clear the tracker so the next query genuinely round-trips through Postgres
        // rather than serving Chunks from the in-memory cache.
        DbContext.ChangeTracker.Clear();

        var sut = new DocumentManager(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            new BackfillStateRepository(DbContext),
            _processor,
            Options.Create(new EmbeddingConfig { Enabled = false }),
            NullLogger<DocumentManager>()
        );

        var workDone = await sut.ChunkDocumentBatch(CancellationToken.None);

        workDone
            .Should()
            .BeTrue("the worker reports that pending documents were handed off to the processor");

        var passed =
            _processor
                .ReceivedCalls()
                .Single(c => c.GetMethodInfo().Name == nameof(IDocumentProcessor.ProcessDocument))
                .GetArguments()[0] as Document;

        passed.Should().NotBeNull();
        passed!.Id.Should().Be(pendingDoc.Id);
    }

    // With the worker a network hop from the database, each round trip of the chunk lane costs a document tens of
    // milliseconds. The locked read brings everything chunking touches, and the all-or-nothing transaction sets no
    // savepoint around the processor's save.
    [Fact]
    public async Task ChunkDocumentBatch_LockedDocument_ArrivesReadyToChunkInOneRoundTrip()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(stock, file, file.Id, DateTime.UtcNow.AddMinutes(-5));
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        await DbContext.SaveChangesAsync();

        var counter = new RoundTripCounter();
        await using var workerContext = Fixture.CreateDbContext(options =>
            options.AddInterceptors(counter)
        );
        var chunks = new ChunkRepository(workerContext);
        var processor = Substitute.For<IDocumentProcessor>();
        int? readsWhileChunking = null;
        string ticker = null;
        processor
            .ProcessDocument(Arg.Any<Document>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var locked = call.Arg<Document>();
                var before = counter.Commands;
                ticker = locked.Issuer.Presentation?.Listing?.Ticker;
                _ = locked.Content.Name;
                _ = locked.Chunks.Count;
                readsWhileChunking = counter.Commands - before;
                locked.ChunkedAt = DateTime.UtcNow;
                await chunks.SaveChanges();
            });
        var sut = new DocumentManager(
            new DocumentRepository(workerContext),
            chunks,
            new BackfillStateRepository(workerContext),
            processor,
            Options.Create(new EmbeddingConfig { Enabled = false }),
            NullLogger<DocumentManager>()
        );

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();

        ticker.Should().Be("AAPL");
        readsWhileChunking
            .Should()
            .Be(0, "the locked read loads the issuer's listing, the content and the chunks");
        counter.Savepoints.Should().Be(0, "a failed document rolls the whole transaction back");
        await using var verify = Fixture.CreateDbContext();
        (await verify.Set<Document>().SingleAsync(d => d.Id == document.Id))
            .ChunkedAt.Should()
            .NotBeNull();
    }

    private sealed class RoundTripCounter : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public int Commands { get; private set; }
        public int Savepoints { get; private set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result
        )
        {
            Commands++;
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Commands++;
            return ValueTask.FromResult(result);
        }

        public InterceptionResult CreatingSavepoint(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result
        )
        {
            Savepoints++;
            return result;
        }

        public ValueTask<InterceptionResult> CreatingSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            Savepoints++;
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task ChunkDocumentBatch_LegacyChunkedDocument_BackfillsMarkerWithoutProcessing()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        DbContext
            .Set<Chunk>()
            .Add(
                new Chunk
                {
                    DocumentId = document.Id,
                    Content = "already chunked",
                    Index = 0,
                    DocumentType = document.DocumentType,
                    Ticker = stock.Presentation.Listing.Ticker,
                    ReportingDate = document.ReportingDate.ToDateTime(
                        TimeOnly.MinValue,
                        DateTimeKind.Utc
                    ),
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var sut = new DocumentManager(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            new BackfillStateRepository(DbContext),
            _processor,
            Options.Create(new EmbeddingConfig { Enabled = false }),
            NullLogger<DocumentManager>()
        );

        var workDone = await sut.ChunkDocumentBatch(CancellationToken.None);

        workDone.Should().BeTrue();
        await _processor.DidNotReceiveWithAnyArgs().ProcessDocument(default, default);
        DbContext.ChangeTracker.Clear();
        var saved = await DbContext.Set<Document>().SingleAsync(d => d.Id == document.Id);
        saved.ChunkedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ChunkDocumentBatch_ConcurrentReset_SkipsLockedDocumentUntilResetCommits()
    {
        var documentId = Guid.NewGuid();
        await using (var seed = Fixture.CreateDbContext())
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Id: Guid.NewGuid(),
                Ticker: "AAPL",
                Name: "Apple Inc."
            );
            var file = MakeFile();
            var document = MakeDocument(
                stock,
                file,
                contentId: file.Id,
                createdAt: DateTime.UtcNow.AddMinutes(-5)
            );
            document.Id = documentId;
            seed.Set<EquityIssuer>().Add(stock);
            seed.Set<File>().Add(file);
            seed.Set<Document>().Add(document);
            seed.Set<Chunk>()
                .Add(
                    new Chunk
                    {
                        DocumentId = document.Id,
                        Content = "legacy chunk",
                        Index = 0,
                        DocumentType = document.DocumentType,
                        Ticker = stock.Presentation.Listing.Ticker,
                        ReportingDate = document.ReportingDate.ToDateTime(
                            TimeOnly.MinValue,
                            DateTimeKind.Utc
                        ),
                    }
                );
            await seed.SaveChangesAsync();
        }

        var resetInterceptor = new ChunkMarkerResetInterceptor(pauseAfterMarkerClear: true);
        await using var resetContext = Fixture.CreateDbContext(options =>
            options.AddInterceptors(resetInterceptor)
        );
        var resetDocument = await resetContext.Set<Document>().SingleAsync(d => d.Id == documentId);
        var resetTask = NewResetService(resetContext).ResetChunks(resetDocument);
        await resetInterceptor.MarkerCleared.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var workerContext = Fixture.CreateDbContext();
        var sut = new DocumentManager(
            new DocumentRepository(workerContext),
            new ChunkRepository(workerContext),
            new BackfillStateRepository(workerContext),
            _processor,
            Options.Create(new EmbeddingConfig { Enabled = false }),
            NullLogger<DocumentManager>()
        );

        try
        {
            (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeFalse();
            await _processor.DidNotReceiveWithAnyArgs().ProcessDocument(default, default);
        }
        finally
        {
            resetInterceptor.ReleaseMarkerClear.SetResult();
        }
        await resetTask.WaitAsync(TimeSpan.FromSeconds(5));

        _processor
            .ProcessDocument(Arg.Any<Document>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var document = call.ArgAt<Document>(0);
                workerContext
                    .Set<Chunk>()
                    .Add(
                        new Chunk
                        {
                            Document = document,
                            Content = "fresh chunk",
                            Index = 0,
                            DocumentType = document.DocumentType,
                            Ticker = document.Issuer.Presentation.Listing.Ticker,
                            ReportingDate = document.ReportingDate.ToDateTime(
                                TimeOnly.MinValue,
                                DateTimeKind.Utc
                            ),
                        }
                    );
                document.ChunkedAt = DateTime.UtcNow;
                await workerContext.SaveChangesAsync();
            });

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();
        await _processor
            .Received(1)
            .ProcessDocument(
                Arg.Is<Document>(d => d.Id == documentId),
                Arg.Any<CancellationToken>()
            );

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(d => d.Id == documentId);
        saved.ChunkedAt.Should().NotBeNull();
        (await verify.Set<Chunk>().CountAsync(c => c.DocumentId == documentId)).Should().Be(1);
    }

    [Fact]
    public async Task ChunkDocumentBatch_WorkerOwnsLock_ResetWaitsAndWinsFinalState()
    {
        var documentId = Guid.NewGuid();
        await using (var seed = Fixture.CreateDbContext())
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Id: Guid.NewGuid(),
                Ticker: "AAPL",
                Name: "Apple Inc."
            );
            var file = MakeFile();
            var document = MakeDocument(
                stock,
                file,
                contentId: file.Id,
                createdAt: DateTime.UtcNow.AddMinutes(-5)
            );
            document.Id = documentId;
            seed.Set<EquityIssuer>().Add(stock);
            seed.Set<File>().Add(file);
            seed.Set<Document>().Add(document);
            await seed.SaveChangesAsync();
        }

        await using var workerContext = Fixture.CreateDbContext();
        var workerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseWorker = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _processor
            .ProcessDocument(Arg.Any<Document>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var document = call.ArgAt<Document>(0);
                workerContext
                    .Set<Chunk>()
                    .Add(
                        new Chunk
                        {
                            Document = document,
                            Content = "fresh chunk",
                            Index = 0,
                            DocumentType = document.DocumentType,
                            Ticker = document.Issuer.Presentation.Listing.Ticker,
                            ReportingDate = document.ReportingDate.ToDateTime(
                                TimeOnly.MinValue,
                                DateTimeKind.Utc
                            ),
                        }
                    );
                document.ChunkedAt = DateTime.UtcNow;
                await workerContext.SaveChangesAsync();
                workerEntered.SetResult();
                await releaseWorker.Task;
            });

        var sut = new DocumentManager(
            new DocumentRepository(workerContext),
            new ChunkRepository(workerContext),
            new BackfillStateRepository(workerContext),
            _processor,
            Options.Create(new EmbeddingConfig { Enabled = false }),
            NullLogger<DocumentManager>()
        );
        var workerTask = sut.ChunkDocumentBatch(CancellationToken.None);
        await workerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var resetInterceptor = new ChunkMarkerResetInterceptor(pauseAfterMarkerClear: false);
        await using var resetContext = Fixture.CreateDbContext(options =>
            options.AddInterceptors(resetInterceptor)
        );
        var resetDocument = await resetContext.Set<Document>().SingleAsync(d => d.Id == documentId);
        var resetTask = NewResetService(resetContext).ResetChunks(resetDocument);
        await resetInterceptor.MarkerClearStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            var completed = await Task.WhenAny(
                resetTask,
                Task.Delay(TimeSpan.FromMilliseconds(250))
            );
            completed.Should().NotBe(resetTask, "the reset must wait for the worker's row lock");
        }
        finally
        {
            releaseWorker.SetResult();
        }

        (await workerTask).Should().BeTrue();
        await resetTask.WaitAsync(TimeSpan.FromSeconds(5));

        await using var verify = Fixture.CreateDbContext();
        var saved = await verify.Set<Document>().SingleAsync(d => d.Id == documentId);
        saved.ChunkedAt.Should().BeNull();
        (await verify.Set<Chunk>().AnyAsync(c => c.DocumentId == documentId)).Should().BeFalse();
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_PendingChunks_PassesOnlyChunks_WithoutEmbeddingsToProcessor()
    {
        // Parallel concern to ChunkDocumentBatch: the embedding batch's query
        // .Where(c => !c.Embeddings.Any()) must filter on a navigation collection,
        // which only behaves correctly against real Postgres. The unit-tier
        // DocumentManagerTests exercises only the IsConfigured guard clauses for
        // this method — the actual query is exclusively pinned here.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );

        var pendingChunk = MakeChunk(
            document,
            content: "needs embedding",
            index: 0,
            createdAt: DateTime.UtcNow.AddMinutes(-3)
        );
        var embeddedChunk = MakeChunk(
            document,
            content: "already embedded",
            index: 1,
            createdAt: DateTime.UtcNow.AddMinutes(-4)
        );
        var existingEmbedding = new Embedding
        {
            Id = Guid.NewGuid(),
            ChunkId = embeddedChunk.Id,
            Model = "test-model",
            Vector = new Vector(new ReadOnlyMemory<float>(new[] { 1f, 0f, 0f })),
            VectorDimension = 3,
        };

        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        DbContext.Set<Chunk>().AddRange(pendingChunk, embeddedChunk);
        DbContext.Set<Embedding>().Add(existingEmbedding);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var sut = new DocumentManager(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            new BackfillStateRepository(DbContext),
            _processor,
            // IsConfigured is computed from Enabled + BaseUrl + ModelName; without these
            // the guard returns false before the query runs and the test pins nothing.
            Options.Create(
                new EmbeddingConfig
                {
                    Enabled = true,
                    BaseUrl = "http://localhost:11434",
                    ModelName = "test-model",
                }
            ),
            NullLogger<DocumentManager>()
        );

        var workDone = await sut.GenerateEmbeddingBatch(
            new BackfillCursor("chunk-embedding"),
            CancellationToken.None
        );

        workDone
            .Should()
            .BeTrue(
                "the worker reports that embedding-less chunks were handed off to the processor"
            );

        var passed =
            _processor
                .ReceivedCalls()
                .Single(c =>
                    c.GetMethodInfo().Name == nameof(IDocumentProcessor.GenerateEmbeddings)
                )
                .GetArguments()[0] as IReadOnlyCollection<Chunk>;

        passed.Should().NotBeNull();
        passed!
            .Select(c => c.Id)
            .Should()
            .ContainSingle(
                id => id == pendingChunk.Id,
                "only the embedding-less chunk survives the !c.Embeddings.Any() filter"
            );

        var state = await new BackfillStateRepository(DbContext).GetByName("chunk-embedding");
        state
            .Floor.Should()
            .BeCloseTo(
                DateTime.UtcNow - BackfillCursor.BoundedRescanCommitMargin,
                TimeSpan.FromMinutes(1)
            );
        state.LastFullRescanAt.Should().NotBeNull();
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_RestartAfterAdvance_ResumesFromPersistedFloorAndUpdatesInPlace()
    {
        // Simulates a worker restart between two batches: the second batch runs on a FRESH
        // cursor that must hydrate the persisted frontier, resume via the floored path (no
        // corpus re-scan), and persist the next advance as an in-place UPDATE of the single
        // BackfillState row. Reverting PersistCursor to lean on implicit change tracking, or
        // dropping hydration, would fail this — the floor would stay stale and the daily scan
        // would re-run on every restart, the exact regression this fix prevents.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-10)
        );
        var firstChunk = MakeChunk(
            document,
            content: "first",
            index: 0,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );

        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        DbContext.Set<Chunk>().Add(firstChunk);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var initial = new BackfillCursor("chunk-embedding");
        initial.Hydrate(firstChunk.CreationTime.AddMinutes(-1), DateTime.UtcNow);
        await NewEmbeddingManager().GenerateEmbeddingBatch(initial, CancellationToken.None);

        var afterFirst = await new BackfillStateRepository(DbContext).GetByName("chunk-embedding");
        afterFirst.Should().NotBeNull();
        afterFirst!.Floor.Should().BeCloseTo(firstChunk.CreationTime, TimeSpan.FromMicroseconds(1));
        var stampAfterFirst = afterFirst.LastFullRescanAt;
        stampAfterFirst.Should().NotBeNull();
        DbContext.ChangeTracker.Clear();

        // Mark the first chunk embedded so it leaves the pending filter, then seed a newer
        // pending chunk that only a floored resume from the persisted frontier will reach.
        DbContext
            .Set<Embedding>()
            .Add(
                new Embedding
                {
                    Id = Guid.NewGuid(),
                    ChunkId = firstChunk.Id,
                    Model = "test-model",
                    Vector = new Vector(new ReadOnlyMemory<float>(new[] { 1f, 0f, 0f })),
                    VectorDimension = 3,
                }
            );
        var secondChunk = MakeChunk(
            document,
            content: "second",
            index: 1,
            createdAt: DateTime.UtcNow.AddMinutes(-2)
        );
        DbContext.Set<Chunk>().Add(secondChunk);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        // Second batch on a brand-new cursor (the restart): hydrate → floored resume → advance.
        await NewEmbeddingManager()
            .GenerateEmbeddingBatch(new BackfillCursor("chunk-embedding"), CancellationToken.None);

        var rows = await new BackfillStateRepository(DbContext)
            .GetAll()
            .Where(s => s.Name == "chunk-embedding")
            .ToListAsync();
        rows.Should().ContainSingle("the advance is an in-place UPDATE, never a second row");
        rows[0]
            .Floor.Should()
            .BeCloseTo(
                secondChunk.CreationTime,
                TimeSpan.FromMicroseconds(1),
                "the UPDATE persisted the new frontier"
            );
        rows[0]
            .LastFullRescanAt.Should()
            .BeCloseTo(
                stampAfterFirst!.Value,
                TimeSpan.FromMicroseconds(1),
                "the restart hydrated the frontier and resumed via the floored path, so no new full scan ran"
            );
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_DrainedFrontier_RescansFromTheLookbackAndRemembersTheStraggler()
    {
        // The first bounded rescan in a process reads a lookback behind the drained floor:
        // it takes a straggler inside that window, leaves an older one to the daily full scan,
        // and the straggler it read, still unembedded, is where the next rescan must start.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddDays(-3)
        );
        var frontier = MakeChunk(
            document,
            content: "embedded frontier",
            index: 0,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );
        var straggler = MakeChunk(
            document,
            content: "straggler",
            index: 1,
            createdAt: frontier.CreationTime.AddHours(-20)
        );
        var laterStraggler = MakeChunk(
            document,
            content: "later straggler",
            index: 3,
            createdAt: frontier.CreationTime.AddHours(-10)
        );
        var older = MakeChunk(
            document,
            content: "behind the window",
            index: 2,
            createdAt: frontier.CreationTime.AddDays(-2)
        );

        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        DbContext.Set<Chunk>().AddRange(frontier, straggler, laterStraggler, older);
        DbContext
            .Set<Embedding>()
            .Add(
                new Embedding
                {
                    Id = Guid.NewGuid(),
                    ChunkId = frontier.Id,
                    Model = "test-model",
                    Vector = new Vector(new ReadOnlyMemory<float>(new[] { 1f, 0f, 0f })),
                    VectorDimension = 3,
                }
            );
        DbContext
            .Set<BackfillState>()
            .Add(
                new BackfillState
                {
                    Name = "chunk-embedding",
                    Floor = frontier.CreationTime,
                    LastFullRescanAt = DateTime.UtcNow,
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        List<Chunk> processed = null;
        _processor
            .GenerateEmbeddings(
                Arg.Do<List<Chunk>>(chunks => processed = chunks),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);
        var cursor = new BackfillCursor("chunk-embedding");

        var workDone = await NewEmbeddingManager()
            .GenerateEmbeddingBatch(cursor, CancellationToken.None);

        workDone.Should().BeTrue();
        processed.Select(chunk => chunk.Id).Should().Equal(straggler.Id, laterStraggler.Id);
        cursor.Floor.Should().BeCloseTo(laterStraggler.CreationTime, TimeSpan.FromMicroseconds(1));
        cursor.TryStartBoundedRescan(DateTime.UtcNow.AddHours(2)).Should().BeTrue();
        cursor
            .BoundedRescanFloor.Should()
            .BeCloseTo(
                straggler.CreationTime - BackfillCursor.BoundedRescanCommitMargin,
                TimeSpan.FromMicroseconds(1)
            );
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_AfterARescan_ReadsOnlyFromTheOldestRowReadSince()
    {
        // Once this process has rescanned, the next rescan starts at the floor it last started
        // from less the commit margin, not a full lookback behind the frontier.
        var (frontier, near, far) = await SeedRescanWindow();
        var cursor = new BackfillCursor("chunk-embedding");
        cursor.Hydrate(frontier.CreationTime, DateTime.UtcNow);
        cursor.TryStartBoundedRescan(DateTime.UtcNow.AddHours(-2)).Should().BeTrue();
        cursor.CompleteBoundedRescan();
        List<Chunk> processed = null;
        _processor
            .GenerateEmbeddings(
                Arg.Do<List<Chunk>>(chunks => processed = chunks),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.CompletedTask);

        (await NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();

        processed.Select(chunk => chunk.Id).Should().Equal(near.Id);
        far.CreationTime.Should().BeBefore(cursor.BoundedRescanFloor!.Value);
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_RescanBatchFaults_KeepsItsRowsInTheNextRescan()
    {
        // A rescan batch that throws never advances, so its oldest row must already be recorded
        // or the next rescan would start past it.
        var (frontier, near, _) = await SeedRescanWindow();
        var cursor = new BackfillCursor("chunk-embedding");
        cursor.Hydrate(frontier.CreationTime, DateTime.UtcNow);
        cursor.TryStartBoundedRescan(DateTime.UtcNow.AddHours(-2)).Should().BeTrue();
        cursor.CompleteBoundedRescan();
        _processor
            .GenerateEmbeddings(Arg.Any<List<Chunk>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("embedding server down")));

        var act = () =>
            NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        cursor.TryStartBoundedRescan(DateTime.UtcNow.AddHours(2)).Should().BeTrue();
        cursor
            .BoundedRescanFloor.Should()
            .BeCloseTo(
                near.CreationTime - BackfillCursor.BoundedRescanCommitMargin,
                TimeSpan.FromMicroseconds(1)
            );
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_RescanQueryFaults_KeepsTheSameWindowDue()
    {
        // A rescan query that times out read nothing, so the next rescan must start from the
        // same floor instead of past the rows a batch read before it.
        var (frontier, near, _) = await SeedRescanWindow();
        var cursor = new BackfillCursor("chunk-embedding");
        cursor.Hydrate(frontier.CreationTime, DateTime.UtcNow);
        cursor.TryStartBoundedRescan(DateTime.UtcNow.AddHours(-2)).Should().BeTrue();
        cursor.CompleteBoundedRescan();
        cursor.NoteRead(near.CreationTime);
        var manager = new DocumentManager(
            new DocumentRepository(DbContext),
            new SecondReadFailsChunkRepository(DbContext),
            new BackfillStateRepository(DbContext),
            _processor,
            Options.Create(
                new EmbeddingConfig
                {
                    Enabled = true,
                    BaseUrl = "http://localhost:11434",
                    ModelName = "test-model",
                }
            ),
            NullLogger<DocumentManager>()
        );

        var act = () => manager.GenerateEmbeddingBatch(cursor, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        var failedFloor = cursor.BoundedRescanFloor;
        failedFloor
            .Should()
            .BeCloseTo(
                near.CreationTime - BackfillCursor.BoundedRescanCommitMargin,
                TimeSpan.FromMicroseconds(1)
            );
        cursor.TryStartBoundedRescan(DateTime.UtcNow.AddHours(2)).Should().BeTrue();
        cursor.BoundedRescanFloor.Should().Be(failedFloor);
    }

    // The floored read succeeds and the bounded rescan read after it times out.
    private sealed class SecondReadFailsChunkRepository(
        Equibles.Data.EquiblesFinancialDbContext dbContext
    ) : ChunkRepository(dbContext)
    {
        private int _reads;

        public override IQueryable<Chunk> GetAll() =>
            ++_reads == 2 ? throw new TimeoutException("bounded rescan timed out") : base.GetAll();
    }

    // An embedded frontier chunk with one unembedded chunk 30 minutes and one 10 hours behind it.
    private async Task<(Chunk Frontier, Chunk Near, Chunk Far)> SeedRescanWindow()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddDays(-1)
        );
        var frontier = MakeChunk(
            document,
            content: "embedded frontier",
            index: 0,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );
        var near = MakeChunk(
            document,
            content: "near straggler",
            index: 1,
            createdAt: frontier.CreationTime.AddMinutes(-30)
        );
        var far = MakeChunk(
            document,
            content: "far straggler",
            index: 2,
            createdAt: frontier.CreationTime.AddHours(-10)
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        DbContext.Set<Chunk>().AddRange(frontier, near, far);
        DbContext
            .Set<Embedding>()
            .Add(
                new Embedding
                {
                    Id = Guid.NewGuid(),
                    ChunkId = frontier.Id,
                    Model = "test-model",
                    Vector = new Vector(new ReadOnlyMemory<float>(new[] { 1f, 0f, 0f })),
                    VectorDimension = 3,
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return (frontier, near, far);
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_OldChunk_GetsAVectorWithoutMovingTheStoredFloor()
    {
        var old = (await SeedWalk(1)).Single();
        var floor = DateTime.UtcNow.Date;
        DbContext.Add(new BackfillState { Name = "walk", Floor = floor });
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        SaveVectors();

        var cursor = new BackfillCursor("walk");
        (await NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();

        DbContext.ChangeTracker.Clear();
        (await DbContext.Set<Embedding>().SingleAsync()).ChunkId.Should().Be(old.Id);
        var state = await new BackfillStateRepository(DbContext).GetByName("walk");
        state.Floor.Should().Be(floor);
        state.LastFullRescanAt.Should().NotBeNull();
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_MoreMissingThanFit_ReturnsEachOnceInIdOrder()
    {
        var chunks = await SeedWalk(7);
        var cursor = new BackfillCursor("walk") { RangeSize = 5, BatchSize = 2 };
        var batches = new List<Guid[]>();
        _processor
            .GenerateEmbeddings(Arg.Any<List<Chunk>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                batches.Add(call.Arg<List<Chunk>>().Select(c => c.Id).ToArray());
                return Task.CompletedTask;
            });

        // Leave the rows missing, so duplicate reads would reach the processor again.
        for (var i = 0; i < 4; i++)
            (await NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None))
                .Should()
                .BeTrue();
        (await NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None))
            .Should()
            .BeFalse();
        batches.Select(b => b.Length).Should().Equal(2, 2, 2, 1);
        batches.SelectMany(b => b).Should().Equal(chunks.Select(c => c.Id));
        cursor.LastFullRescanAt.Should().NotBeNull();
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_RestartAfterFirstRange_RevisitsItAndOnlyStampsAtEnd()
    {
        var chunks = await SeedWalk(2);
        DbContext.Add(
            new BackfillState { Name = "walk", LastFullRescanAt = DateTime.UtcNow.AddHours(-2) }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        SaveVectors();
        var cursor = new BackfillCursor("walk") { RangeSize = 1 };
        (await NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();
        DbContext.ChangeTracker.Clear();
        var state = await new BackfillStateRepository(DbContext).GetByName(cursor.Name);
        state.Floor.Should().NotBeNull();
        state.LastFullRescanAt.Should().BeNull();

        var restarted = new BackfillCursor("walk") { RangeSize = 1 };
        (await NewEmbeddingManager().GenerateEmbeddingBatch(restarted, CancellationToken.None))
            .Should()
            .BeTrue();
        restarted.LastFullRescanAt.Should().BeNull();
        (await DbContext.Set<Embedding>().SingleAsync()).ChunkId.Should().Be(chunks[0].Id);
        (await NewEmbeddingManager().GenerateEmbeddingBatch(restarted, CancellationToken.None))
            .Should()
            .BeTrue();
        restarted.LastFullRescanAt.Should().BeNull();
        (await NewEmbeddingManager().GenerateEmbeddingBatch(restarted, CancellationToken.None))
            .Should()
            .BeFalse();
        DbContext.ChangeTracker.Clear();
        var completed = await new BackfillStateRepository(DbContext).GetByName(cursor.Name);
        completed.LastFullRescanAt.Should().NotBeNull();
        (await DbContext.Set<Embedding>().CountAsync()).Should().Be(2);

        var afterCompletion = new BackfillCursor("walk") { RangeSize = 1 };
        (
            await NewEmbeddingManager()
                .GenerateEmbeddingBatch(afterCompletion, CancellationToken.None)
        )
            .Should()
            .BeFalse();
        afterCompletion.LastFullRescanAt.Should().Be(completed.LastFullRescanAt);
    }

    [Fact]
    public async Task GenerateEmbeddingBatch_NoFloor_PrioritizesNewArrivalBehindWalkPosition()
    {
        var chunks = await SeedWalk(3);
        SaveVectors();
        var cursor = new BackfillCursor("walk") { RangeSize = 2 };
        var start = DateTime.UtcNow;
        (await NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();
        cursor.Floor.Should().BeOnOrAfter(start - BackfillCursor.BoundedRescanCommitMargin);
        var document = await DbContext.Set<Document>().SingleAsync();
        var arrival = MakeChunk(document, "new", 4, DateTime.UtcNow);
        arrival.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        DbContext.Add(arrival);
        await DbContext.SaveChangesAsync();

        (await NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();
        (await DbContext.Set<Embedding>().AnyAsync(e => e.ChunkId == arrival.Id)).Should().BeTrue();
        (await DbContext.Set<Embedding>().AnyAsync(e => e.ChunkId == chunks[2].Id))
            .Should()
            .BeFalse();
        (await NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();
        (await DbContext.Set<Embedding>().CountAsync()).Should().Be(4);
        cursor.Floor.Should().BeCloseTo(arrival.CreationTime, TimeSpan.FromMicroseconds(1));
    }

    [Fact]
    public async Task ProcessArchiveBatch_FullPageOfLiveIds_ContinuesInsideTheRange()
    {
        await SeedWalk(2);
        var doc = await DbContext.Set<Document>().SingleAsync();
        var archive = MakeDocument(
            await DbContext.Set<EquityIssuer>().SingleAsync(),
            null,
            doc.ContentId,
            doc.CreationTime
        );
        archive.ChunkedAt = doc.ChunkedAt;
        var last = MakeChunk(archive, "archive", 0, doc.CreationTime);
        last.Id = Guid.Parse("03000000-0000-0000-0000-000000000000");
        DbContext.AddRange(
            archive,
            last,
            new SecArchiveDocument
            {
                DocumentId = archive.Id,
                AccessionNumber = "0000000001-26-000001",
                FilerCik = "0000000001",
                Form = "10-K",
                FilingDate = archive.ReportingDate,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        SaveVectors();
        var cursor = new BackfillCursor("archive") { RangeSize = 3, BatchSize = 2 };

        (await NewEmbeddingManager().ProcessArchiveBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();
        (await DbContext.Set<Embedding>().CountAsync()).Should().Be(0);
        (await NewEmbeddingManager().ProcessArchiveBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();
        (await DbContext.Set<Embedding>().SingleAsync()).ChunkId.Should().Be(last.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenerateEmbeddingBatch_RepeatedFailure_PausesThenSkipsOnlyThatBatch(
        bool statement
    )
    {
        var chunks = await SeedWalk(3);
        var cursor = new BackfillCursor("walk") { RangeSize = 3, BatchSize = 1 };
        var clock = new Clock();
        var attempts = new List<Guid>();
        var fail = true;
        _processor
            .GenerateEmbeddings(Arg.Any<List<Chunk>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                attempts.Add(call.Arg<List<Chunk>>().Single().Id);
                if (fail)
                    throw new TimeoutException("vector request");
                return Task.CompletedTask;
            });
        await using var db = Fixture.CreateDbContext(o => o.AddInterceptors(new FailRangeEnd()));
        var manager = NewEmbeddingManager(clock, statement ? new ChunkRepository(db) : null);
        var act = () => manager.GenerateEmbeddingBatch(cursor, CancellationToken.None);
        // Npgsql wraps transient statement failures, while vector calls throw directly.
        var failure = await act.Should().ThrowAsync<Exception>();
        failure
            .Which.GetBaseException()
            .Should()
            .BeOfType<TimeoutException>()
            .Which.Message.Should()
            .Be(statement ? "range end" : "vector request");
        clock.Now = clock.Now.AddMinutes(29);
        (await act()).Should().BeFalse();
        cursor.LastFullRescanAt.Should().BeNull();
        clock.Now = clock.Now.AddMinutes(1);
        (await act()).Should().BeTrue();
        if (!statement)
            attempts.Should().Equal(chunks[0].Id, chunks[0].Id);

        fail = false;
        (await NewEmbeddingManager(clock).GenerateEmbeddingBatch(cursor, CancellationToken.None))
            .Should()
            .BeTrue();
        attempts.Last().Should().Be(chunks[1].Id);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FailRangeEnd : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("OFFSET", StringComparison.Ordinal))
                throw new TimeoutException("range end");
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private async Task<Chunk[]> SeedWalk(int count)
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "FIX", Name: "Fixture");
        var file = MakeFile();
        var created = DateTime.UtcNow.AddDays(-7);
        var document = MakeDocument(stock, file, file.Id, created);
        document.ChunkedAt = created;
        DbContext.AddRange(stock, file, document);
        var chunks = Enumerable
            .Range(1, count)
            .Select(i =>
            {
                var chunk = MakeChunk(document, $"old {i}", i, created);
                chunk.Id = Guid.Parse($"{i:x8}-0000-0000-0000-000000000000");
                return chunk;
            })
            .ToArray();
        DbContext.AddRange(chunks);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return chunks;
    }

    private void SaveVectors() =>
        _processor
            .GenerateEmbeddings(Arg.Any<List<Chunk>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                foreach (var chunk in call.Arg<List<Chunk>>())
                    DbContext.Add(
                        new Embedding
                        {
                            ChunkId = chunk.Id,
                            Model = "test-model",
                            Vector = new Vector(new ReadOnlyMemory<float>([1f, 0f, 0f])),
                            VectorDimension = 3,
                        }
                    );
                await DbContext.SaveChangesAsync();
            });

    [Fact]
    public async Task GenerateEmbeddingBatch_FrontierBatchFails_KeepsTheFloorAndDailyStamp()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-10)
        );
        var pendingChunk = MakeChunk(
            document,
            content: "needs embedding",
            index: 0,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );

        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        DbContext.Set<Chunk>().Add(pendingChunk);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        _processor
            .GenerateEmbeddings(Arg.Any<List<Chunk>>(), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException(
                    new InvalidOperationException("No embeddings were produced for any chunks")
                )
            );

        var cursor = new BackfillCursor("chunk-embedding");
        var floor = DateTime.UtcNow.Date.AddDays(-1);
        var stamp = floor.AddHours(1);
        DbContext.Add(
            new BackfillState
            {
                Name = cursor.Name,
                Floor = floor,
                LastFullRescanAt = stamp,
            }
        );
        await DbContext.SaveChangesAsync();
        var act = () =>
            NewEmbeddingManager().GenerateEmbeddingBatch(cursor, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        cursor.Floor.Should().Be(floor);
        cursor.LastFullRescanAt.Should().Be(stamp);
        DbContext.ChangeTracker.Clear();
        var state = await new BackfillStateRepository(DbContext).GetByName(cursor.Name);
        state.Floor.Should().Be(floor);
        state.LastFullRescanAt.Should().Be(stamp);
    }

    [Fact]
    public async Task ChunkDocumentBatch_FailingDocument_CountsTheAttemptAndStaysPending()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );

        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        _processor
            .ProcessDocument(Arg.Any<Document>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("content store down")));

        var sut = NewChunkingManager();
        var act = () => sut.ChunkDocumentBatch(CancellationToken.None);

        // Every document in the batch failed, so the systemic-outage backoff guard surfaces —
        // but the attempt must already be persisted despite the chunking transaction's rollback.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Backing off*");

        var stored = await DbContext
            .Set<Document>()
            .AsNoTracking()
            .SingleAsync(d => d.Id == document.Id);
        stored.ChunkedAt.Should().BeNull("a failed document stays pending");
        stored.ChunkAttempts.Should().Be(1, "the rolled-back attempt is still counted");
    }

    [Fact]
    public async Task ChunkDocumentBatch_DocumentAtTheAttemptCeiling_IsParkedNotSelected()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-5)
        );
        document.ChunkAttempts = Document.MaxChunkAttempts;

        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var sut = NewChunkingManager();
        var workDone = await sut.ChunkDocumentBatch(CancellationToken.None);

        workDone.Should().BeFalse("a parked document must not occupy a batch slot");
        _processor.ReceivedCalls().Should().BeEmpty();

        // Parked means still visibly pending — never silently marked complete.
        var stored = await DbContext
            .Set<Document>()
            .AsNoTracking()
            .SingleAsync(d => d.Id == document.Id);
        stored.ChunkedAt.Should().BeNull();
        stored.ChunkAttempts.Should().Be(Document.MaxChunkAttempts);
    }

    [Fact]
    public async Task ResetChunks_ParkedDocument_ReturnsItWithAFreshRetryBudget()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var document = MakeDocument(
            stock,
            file,
            contentId: file.Id,
            createdAt: DateTime.UtcNow.AddMinutes(-10)
        );
        document.ChunkedAt = DateTime.UtcNow.AddMinutes(-9);
        document.ChunkAttempts = Document.MaxChunkAttempts;

        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(document);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var tracked = await DbContext.Set<Document>().SingleAsync(d => d.Id == document.Id);
        await NewResetService(DbContext).ResetChunks(tracked, CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        var stored = await DbContext
            .Set<Document>()
            .AsNoTracking()
            .SingleAsync(d => d.Id == document.Id);
        stored.ChunkedAt.Should().BeNull("the reset returns the document to the pending queue");
        stored.ChunkAttempts.Should().Be(0, "a returning document gets a fresh retry budget");
    }

    // Issue 4913: probing every pending document for chunks kept a large queue from ever being chunked.
    [Fact]
    public async Task ChunkDocumentBatch_QueueLargerThanABatchWithoutLegacyRows_DrainsOnlyTheBatchAndChunksInTheFirstCycle()
    {
        var pending = await SeedPending(BatchSize + 76, _ => false);
        var recorder = new ChunkLaneRecorder();
        await using var workerContext = Fixture.CreateDbContext(options =>
            options.AddInterceptors(recorder)
        );

        (await NewChunkingManager(workerContext).ChunkDocumentBatch(CancellationToken.None))
            .Should()
            .BeTrue();

        ProcessedIds().Should().Equal(pending.Take(BatchSize), "chunking starts at once");
        recorder
            .DrainCandidates.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                pending.Take(BatchSize),
                "the drain may probe only the documents this cycle would chunk"
            );
    }

    [Fact]
    public async Task ChunkDocumentBatch_MixedBatch_MarksLegacyRowsAndChunksTheRestInOneCycle()
    {
        var pending = await SeedPending(6, i => i % 2 == 0);
        var chunkless = pending.Where((_, i) => i % 2 == 1).ToList();
        var recorder = new ChunkLaneRecorder();
        await using var workerContext = Fixture.CreateDbContext(options =>
            options.AddInterceptors(recorder)
        );
        ProcessorChunksInto(workerContext);
        var sut = NewChunkingManager(workerContext);

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();

        (await MarkedIds()).Should().BeEquivalentTo(pending, "one cycle completes both kinds");
        ProcessedIds().Should().Equal(chunkless);
        recorder
            .Claimed.Should()
            .Equal(chunkless, "a legacy document is marked without loading its text or chunks");
        (await ChunkCounts()).Should().OnlyContain(count => count == 1);
        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ChunkDocumentBatch_AllLegacyBatch_ReportsProgressAndTheNextCycleGoesOn()
    {
        var pending = await SeedPending(BatchSize + 1, i => i < BatchSize);
        await using var workerContext = Fixture.CreateDbContext();
        ProcessorChunksInto(workerContext);
        var sut = NewChunkingManager(workerContext);

        (await sut.ChunkDocumentBatch(CancellationToken.None))
            .Should()
            .BeTrue("the worker sleeps on false although a document still waits");
        ProcessedIds().Should().BeEmpty();
        (await MarkedIds()).Should().BeEquivalentTo(pending.Take(BatchSize));

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();
        ProcessedIds().Should().Equal(pending[^1]);
        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task ChunkDocumentBatch_NothingPending_IssuesNoDrain()
    {
        await SeedPending(2, _ => true);
        await using (var seed = Fixture.CreateDbContext())
        {
            await seed.Set<Document>()
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.ChunkedAt, DateTime.UtcNow));
        }
        var recorder = new ChunkLaneRecorder();
        await using var workerContext = Fixture.CreateDbContext(options =>
            options.AddInterceptors(recorder)
        );

        (await NewChunkingManager(workerContext).ChunkDocumentBatch(CancellationToken.None))
            .Should()
            .BeFalse();

        recorder.DrainCandidates.Should().BeEmpty();
        recorder.Claimed.Should().BeEmpty();
    }

    [Fact]
    public async Task ChunkDocumentBatch_LegacyRowsBeyondTheFirstBatch_AreMarkedOldestFirstOverSuccessiveCycles()
    {
        var pending = await SeedPending(2 * BatchSize + 10, i => i >= BatchSize);
        await using var workerContext = Fixture.CreateDbContext();
        ProcessorChunksInto(workerContext);
        var sut = NewChunkingManager(workerContext);

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();
        (await MarkedIds())
            .Should()
            .BeEquivalentTo(
                pending.Take(BatchSize),
                "legacy rows further back do not hold up the oldest documents"
            );
        ProcessedIds().Should().Equal(pending.Take(BatchSize));

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();
        (await MarkedIds()).Should().BeEquivalentTo(pending.Take(2 * BatchSize));

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();
        (await MarkedIds()).Should().BeEquivalentTo(pending);

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeFalse();
        ProcessedIds().Should().HaveCount(BatchSize, "no legacy row is chunked again");
        (await ChunkCounts()).Should().OnlyContain(count => count == 1);
    }

    [Fact]
    public async Task ChunkDocumentBatch_LegacyRowLockedElsewhere_IsLeftForALaterCycle()
    {
        var pending = await SeedPending(2, i => i == 0);
        var (legacy, chunkless) = (pending[0], pending[1]);
        await using var workerContext = Fixture.CreateDbContext();
        ProcessorChunksInto(workerContext);
        var sut = NewChunkingManager(workerContext);

        await using (var otherContext = Fixture.CreateDbContext())
        {
            await using var otherTransaction = await otherContext.Database.BeginTransactionAsync();
            await otherContext.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "Document" WHERE "Id" = {legacy} FOR UPDATE"""
            );

            (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();
            (await MarkedIds()).Should().Equal(chunkless);
            (await sut.ChunkDocumentBatch(CancellationToken.None))
                .Should()
                .BeFalse("only the locked row is left and nothing can be done for it yet");
            await otherTransaction.RollbackAsync();
        }

        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeTrue();
        (await MarkedIds()).Should().BeEquivalentTo(pending);
        ProcessedIds().Should().Equal(chunkless);
        (await ChunkCounts()).Should().OnlyContain(count => count == 1);
        (await sut.ChunkDocumentBatch(CancellationToken.None)).Should().BeFalse();
    }

    // The documents of one cycle: DocumentManager's own load size.
    private const int BatchSize = 1024;

    /// <summary>
    /// Stores documents without a completion marker, oldest first, and returns their ids in that
    /// order. Those <paramref name="isLegacy"/> picks already have a chunk.
    /// </summary>
    private async Task<List<Guid>> SeedPending(int count, Func<int, bool> isLegacy)
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var oldest = DateTime.UtcNow.AddDays(-1);
        var documents = Enumerable
            .Range(0, count)
            .Select(i =>
            {
                var file = MakeFile();
                var document = MakeDocument(stock, file, file.Id, oldest.AddSeconds(i));
                document.Content = file;
                return document;
            })
            .ToList();

        await using var seed = Fixture.CreateDbContext();
        seed.Set<EquityIssuer>().Add(stock);
        seed.Set<Document>().AddRange(documents);
        seed.Set<Chunk>()
            .AddRange(
                documents
                    .Where((_, i) => isLegacy(i))
                    .Select(d => MakeChunk(d, "legacy chunk", index: 0, d.CreationTime))
            );
        await seed.SaveChangesAsync();
        return documents.Select(d => d.Id).ToList();
    }

    private void ProcessorChunksInto(Equibles.Data.EquiblesFinancialDbContext context) =>
        _processor
            .ProcessDocument(Arg.Any<Document>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var document = call.Arg<Document>();
                context
                    .Set<Chunk>()
                    .Add(MakeChunk(document, "fresh chunk", index: 0, DateTime.UtcNow));
                document.ChunkedAt = DateTime.UtcNow;
                await context.SaveChangesAsync();
            });

    private List<Guid> ProcessedIds() =>
        _processor
            .ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IDocumentProcessor.ProcessDocument))
            .Select(c => ((Document)c.GetArguments()[0]).Id)
            .ToList();

    private async Task<List<Guid>> MarkedIds()
    {
        await using var verify = Fixture.CreateDbContext();
        return await verify
            .Set<Document>()
            .Where(d => d.ChunkedAt != null)
            .Select(d => d.Id)
            .ToListAsync();
    }

    private async Task<List<int>> ChunkCounts()
    {
        await using var verify = Fixture.CreateDbContext();
        return await verify.Set<Document>().Select(d => d.Chunks.Count).ToListAsync();
    }

    /// <summary>
    /// Notes which documents each drain statement may look at (null when the statement names none,
    /// so that it searches the whole queue) and which documents are locked and loaded to be chunked.
    /// </summary>
    private sealed class ChunkLaneRecorder : DbCommandInterceptor
    {
        public List<IReadOnlyCollection<Guid>> DrainCandidates { get; } = [];
        public List<Guid> Claimed { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            if (!command.CommandText.Contains("SKIP LOCKED", StringComparison.Ordinal))
                return;

            var values = command.Parameters.Cast<DbParameter>().Select(p => p.Value).ToList();
            if (command.CommandText.Contains("UPDATE \"Document\"", StringComparison.Ordinal))
                DrainCandidates.Add(values.OfType<IReadOnlyCollection<Guid>>().SingleOrDefault());
            else
                Claimed.Add(values.OfType<Guid>().Single());
        }
    }

    private DocumentManager NewChunkingManager() => NewChunkingManager(DbContext);

    private DocumentManager NewChunkingManager(Equibles.Data.EquiblesFinancialDbContext context) =>
        new(
            new DocumentRepository(context),
            new ChunkRepository(context),
            new BackfillStateRepository(context),
            _processor,
            Options.Create(new EmbeddingConfig { Enabled = false }),
            NullLogger<DocumentManager>()
        );

    private DocumentManager NewEmbeddingManager(
        TimeProvider clock = null,
        ChunkRepository chunks = null
    ) =>
        new(
            new DocumentRepository(DbContext),
            chunks ?? new ChunkRepository(DbContext),
            new BackfillStateRepository(DbContext),
            _processor,
            Options.Create(
                new EmbeddingConfig
                {
                    Enabled = true,
                    BaseUrl = "http://localhost:11434",
                    ModelName = "test-model",
                }
            ),
            NullLogger<DocumentManager>(),
            clock
        );

    private static DocumentPersistenceService NewResetService(
        Equibles.Data.EquiblesFinancialDbContext dbContext
    ) =>
        new(
            new DocumentRepository(dbContext),
            new ChunkRepository(dbContext),
            Substitute.For<IFileManager>(),
            null,
            Substitute.For<IBus>()
        );

    private sealed class ChunkMarkerResetInterceptor(bool pauseAfterMarkerClear)
        : DbCommandInterceptor
    {
        public TaskCompletionSource MarkerClearStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource MarkerCleared { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseMarkerClear { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (IsMarkerClear(command))
                MarkerClearStarted.TrySetResult();

            return ValueTask.FromResult(result);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            if (!IsMarkerClear(command))
                return result;

            MarkerCleared.TrySetResult();
            if (pauseAfterMarkerClear)
                await ReleaseMarkerClear.Task.WaitAsync(cancellationToken);

            return result;
        }

        private static bool IsMarkerClear(DbCommand command) =>
            command.CommandText.Contains("UPDATE \"Document\"", StringComparison.Ordinal)
            && command.CommandText.Contains("\"ChunkedAt\"", StringComparison.Ordinal);
    }

    private static Chunk MakeChunk(
        Document document,
        string content,
        int index,
        DateTime createdAt
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            DocumentId = document.Id,
            Content = content,
            Index = index,
            StartPosition = index * 100,
            EndPosition = (index + 1) * 100,
            StartLineNumber = index + 1,
            DocumentType = document.DocumentType,
            Ticker = "AAPL",
            ReportingDate = document.ReportingDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            CreationTime = createdAt,
        };

    private static File MakeFile() =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "filing",
            Extension = "html",
            ContentType = "text/html",
            Size = 2,
            FileContent = new FileContent { Bytes = [0x01, 0x02] },
        };

    private static Document MakeDocument(
        EquityIssuer stock,
        File file,
        Guid contentId,
        DateTime createdAt
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            ContentId = contentId,
            DocumentType = DocumentType.TenK,
            ReportingDate = new DateOnly(2024, 3, 15),
            ReportingForDate = new DateOnly(2023, 12, 31),
            LineCount = 1,
            SourceUrl = "https://example.test/filing",
            CreationTime = createdAt,
        };
}
