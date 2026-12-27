using System.Data;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService.Services;

[Service]
public class DocumentManager
{
    // The live embedding lane's frontier, by which other lanes find the chunks it has yet to embed.
    internal const string EmbeddingCursorName = "chunk-embedding";

    private const int DefaultLoadSize = 1024;

    private readonly DocumentRepository _documentRepository;
    private readonly ChunkRepository _chunkRepository;
    private readonly BackfillStateRepository _backfillStateRepository;
    private readonly IDocumentProcessor _documentProcessor;
    private readonly EmbeddingConfig _embeddingConfig;
    private readonly int _loadSize;
    private readonly TimeProvider _clock;
    private readonly ILogger<DocumentManager> _logger;

    public DocumentManager(
        DocumentRepository documentRepository,
        ChunkRepository chunkRepository,
        BackfillStateRepository backfillStateRepository,
        IDocumentProcessor documentProcessor,
        IOptions<EmbeddingConfig> embeddingConfig,
        ILogger<DocumentManager> logger,
        TimeProvider clock = null
    )
    {
        _documentRepository = documentRepository;
        _chunkRepository = chunkRepository;
        _backfillStateRepository = backfillStateRepository;
        _documentProcessor = documentProcessor;
        _embeddingConfig = embeddingConfig.Value;
        _loadSize = Math.Max(DefaultLoadSize, _embeddingConfig.BatchSize);
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    // The chunk loader reads the partial pending index.
    public Task<bool> ChunkDocumentBatch(CancellationToken cancellationToken) =>
        ChunkBatch(archive: false, _loadSize, cancellationToken);

    private async Task<bool> ChunkBatch(
        bool archive,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var pendingDocumentIds = await _documentRepository
            .GetPendingChunkDocumentIds(archive)
            .Take(limit)
            .ToListAsync(cancellationToken);

        if (pendingDocumentIds.Count == 0)
            return false;

        // Documents chunked before the completion marker existed are marked without loading their
        // text. Only this batch is probed for chunks: probing the whole queue costs one lookup per
        // pending document whenever no such document is left, which keeps chunking from starting.
        var markedIds = archive
            ? []
            : await _documentRepository.BackfillLegacyChunked(
                pendingDocumentIds,
                UtcNow,
                cancellationToken
            );
        var chunklessIds = pendingDocumentIds.Except(markedIds).ToList();
        if (chunklessIds.Count == 0)
            return true;

        _logger.LogInformation("Chunking {Count} documents", chunklessIds.Count);
        var attempted = 0;
        var progressed = 0;
        foreach (var documentId in chunklessIds)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            using var savepoints = _documentRepository.WithoutAutoSavepoints();
            await using var transaction = await _documentRepository.CreateTransaction(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
            try
            {
                var document = await _documentRepository.GetPendingForUpdate(
                    documentId,
                    cancellationToken
                );
                if (document == null)
                    continue;

                attempted++;
                await _documentProcessor.ProcessDocument(document, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                progressed++;
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync(cancellationToken);
                _logger.LogError(ex, "Error chunking document {DocumentId}", documentId);

                // A shutdown mid-chunk is not a document fault, so only a genuine failure
                // consumes retry budget.
                if (!cancellationToken.IsCancellationRequested)
                {
                    await RecordChunkAttempt(documentId, cancellationToken);
                }
            }
            finally
            {
                _documentRepository.ClearChangeTracker();
            }
        }

        if (!cancellationToken.IsCancellationRequested && attempted > 0 && progressed == 0)
        {
            throw new InvalidOperationException(
                $"Chunking failed for all {attempted} documents in the batch — the content "
                    + "store is likely unavailable. Backing off this cycle."
            );
        }

        return progressed > 0 || markedIds.Count > 0;
    }

    // The failed transaction rolled back every tracked change, so the retry bookkeeping is
    // persisted separately, exactly like the normalization lane's attempt counter. A document
    // that reaches the ceiling stays pending-but-parked: visible to queries, no longer selected.
    private async Task RecordChunkAttempt(Guid documentId, CancellationToken cancellationToken)
    {
        try
        {
            var attempts = await _documentRepository.PersistChunkAttempt(
                documentId,
                cancellationToken
            );
            if (attempts >= Document.MaxChunkAttempts)
            {
                _logger.LogWarning(
                    "Document {DocumentId} failed chunking {Attempts} times and leaves the "
                        + "pending queue; a content replacement or chunk reset returns it "
                        + "with a fresh budget",
                    documentId,
                    attempts
                );
            }
        }
        catch (Exception ex)
        {
            // Bookkeeping must never mask the original failure; the document simply stays
            // pending and the next cycle retries both the chunking and this counter.
            _logger.LogError(
                ex,
                "Failed to record the chunk attempt for document {DocumentId}",
                documentId
            );
        }
    }

    public Task<bool> GenerateEmbeddingBatch(
        BackfillCursor cursor,
        CancellationToken cancellationToken
    ) => GenerateEmbeddingBatch(cursor, archive: false, cancellationToken);

    internal async Task<bool> ProcessArchiveBatch(
        BackfillCursor cursor,
        CancellationToken cancellationToken
    )
    {
        if (!await _documentRepository.HasArchiveDocuments(cancellationToken))
            return false;

        return await ChunkBatch(archive: true, 1, cancellationToken)
            || (
                !cancellationToken.IsCancellationRequested
                && await GenerateEmbeddingBatch(cursor, archive: true, cancellationToken)
            );
    }

    private async Task<bool> GenerateEmbeddingBatch(
        BackfillCursor cursor,
        bool archive,
        CancellationToken cancellationToken
    )
    {
        if (!_embeddingConfig.IsConfigured)
            return false;

        await HydrateCursor(cursor);
        if (cursor.Floor is { } floor)
        {
            var chunks = await ReadRecent(floor, archive, cancellationToken);
            if (
                chunks.Count == 0
                && cursor.TryStartBoundedRescan(UtcNow)
                && cursor.BoundedRescanFloor is { } boundedFloor
            )
            {
                chunks = await ReadRecent(boundedFloor, archive, cancellationToken);
                cursor.CompleteBoundedRescan();
            }

            if (chunks.Count > 0)
            {
                // A failed batch leaves the frontier in place. Record the oldest straggler
                // before processing so the next hourly window still includes it.
                cursor.NoteRead(chunks[0].CreationTime);
                await Embed(chunks, cancellationToken);
                cursor.Advance(chunks[^1].CreationTime);
                await PersistCursor(cursor);
                return true;
            }
        }

        var needsFloor = cursor.Floor is null;
        if (!cursor.TryStartFullRescan(UtcNow) || cursor.WalkStartedAt is not { } started)
            return false;
        if (needsFloor)
            await PersistCursor(cursor);

        return await WalkRange(cursor, started, archive, cancellationToken);
    }

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    private Task<List<Chunk>> ReadRecent(DateTime floor, bool archive, CancellationToken token) =>
        _chunkRepository
            .GetUnembeddedChunks(archive)
            .Where(c => c.CreationTime >= floor)
            .OrderBy(c => c.CreationTime)
            .Take(_loadSize)
            .ToListAsync(token);

    private async Task Embed(List<Chunk> chunks, CancellationToken token)
    {
        _logger.LogInformation("Generating embeddings for {Count} chunks", chunks.Count);
        await _documentProcessor.GenerateEmbeddings(chunks, token);
        // The processor can return a partial batch on shutdown. Leave it for the next run.
        token.ThrowIfCancellationRequested();
    }

    private async Task<bool> WalkRange(
        BackfillCursor cursor,
        DateTime started,
        bool archive,
        CancellationToken token
    )
    {
        Guid[] ids = null;
        Guid? next;
        var found = 0;
        try
        {
            var end = await _chunkRepository
                .ChunksAfter(cursor.After)
                .OrderBy(c => c.Id)
                .Select(c => (Guid?)c.Id)
                .Skip(cursor.RangeSize - 1)
                .FirstOrDefaultAsync(token);
            ids = await _chunkRepository
                .MissingEmbeddingIds(cursor.After, end)
                .Take(cursor.BatchSize)
                .ToArrayAsync(token);

            // A whole page can belong to the other queue. Only the unfiltered id count
            // tells us whether more missing chunks may follow inside this very range.
            next = ids.Length == cursor.BatchSize ? ids[^1] : end;
            if (ids.Length > 0)
            {
                var chunks = await _chunkRepository
                    .GetUnembeddedChunks(archive)
                    .Where(c => ids.Contains(c.Id))
                    .OrderBy(c => c.Id)
                    .ToListAsync(token);
                found = chunks.Count;
                if (found > 0)
                    await Embed(chunks, token);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            if (cursor.PauseAfterFailure(UtcNow))
                throw;

            // If a statement failed before returning ids, seek one page of plain keys.
            // That bounds the skip even when we couldn't determine the end of the range.
            ids ??= await _chunkRepository
                .ChunksAfter(cursor.After)
                .OrderBy(c => c.Id)
                .Select(c => c.Id)
                .Take(cursor.BatchSize)
                .ToArrayAsync(token);
            if (ids.Length > 0)
            {
                _logger.LogWarning(
                    ex,
                    "{Cursor} skipping {Count} chunk ids starting at {FirstId} after two failures until the next walk",
                    cursor.Name,
                    ids.Length,
                    ids[0]
                );
                cursor.AdvanceRange(ids[^1], found);
                return true;
            }
            next = null;
        }

        if (next is null)
        {
            var finished = UtcNow;
            await PersistCursor(cursor, finished);
            var elapsed = finished - started;
            cursor.AdvanceRange(null, found);
            cursor.CompleteFullRescan(finished);
            _logger.LogInformation(
                "{Cursor} completed {Ranges} ranges and found {Count} chunks without embeddings in {Minutes:F1} minutes",
                cursor.Name,
                cursor.Ranges,
                cursor.Found,
                elapsed.TotalMinutes
            );
            return found > 0;
        }

        // Even an empty range yields immediately to the frontier before the next step.
        cursor.AdvanceRange(next, found);
        return true;
    }

    private async Task HydrateCursor(BackfillCursor cursor)
    {
        if (cursor.IsHydrated)
            return;

        var state = await _backfillStateRepository.GetByName(cursor.Name);
        cursor.Hydrate(state?.Floor, state?.LastFullRescanAt);
    }

    private async Task PersistCursor(BackfillCursor cursor, DateTime? completedAt = null)
    {
        var state = await _backfillStateRepository.GetByName(cursor.Name);
        var isNew = state == null;
        if (isNew)
            state = new BackfillState { Name = cursor.Name };

        state.Floor = cursor.Floor;
        state.LastFullRescanAt = completedAt ?? cursor.LastFullRescanAt;

        if (isNew)
            _backfillStateRepository.Add(state);
        else
            _backfillStateRepository.Update(state);
        await _backfillStateRepository.SaveChanges();
    }
}
