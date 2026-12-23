using System.Data;
using System.Diagnostics;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Cuts the stored text of documents an earlier chunker version chunked again and replaces their
/// passages where they differ, newest filing first. The old passages stay searchable until the new
/// ones commit, and <see cref="Document.ChunkedAt"/> stays as it was: other lanes read a new value
/// there as new text, and this text has not changed.
/// </summary>
public class ChunkReplayService(
    DocumentRepository documentRepository,
    ChunkRepository chunkRepository,
    BackfillStateRepository backfillStateRepository,
    IDocumentProcessor documentProcessor,
    IEnumerable<IChunkReplayHold> holds,
    IOptions<ChunkReplayOptions> options,
    IOptions<EmbeddingConfig> embeddingConfig,
    TimeProvider timeProvider,
    ILogger<ChunkReplayService> logger
)
{
    // A document that failed is tried again only after this, so it neither takes a place in every
    // cycle nor stays behind for good over a fault of the moment.
    internal static readonly TimeSpan FailureRest = TimeSpan.FromDays(7);

    // This many in a row are a store or database that does not answer, not the documents.
    private const int MaxConsecutiveFailures = 3;

    private readonly ChunkReplayOptions _options = options.Value;

    public async Task<ChunkReplayCycle> Replay(
        int chunkAllowance,
        CancellationToken cancellationToken
    )
    {
        var cycle = new ChunkReplayCycle();
        if (chunkAllowance <= 0)
        {
            cycle.Hold = "hourly pace";
            return cycle;
        }

        var (hold, room) = await FindRoom(cancellationToken);
        if (hold != null)
        {
            cycle.Hold = hold;
            return cycle;
        }

        var pending = await documentRepository
            .GetPendingChunkReplay(timeProvider.GetUtcNow().UtcDateTime - FailureRest)
            .Take(_options.MaxDocumentsPerCycle)
            .Select(document => document.Id)
            .ToListAsync(cancellationToken);

        var failuresInARow = 0;
        foreach (var documentId in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cycle.ChunksWritten >= chunkAllowance)
                break;
            if (cycle.Replaced.Count >= room)
                cycle.Hold = "replayed documents await embeddings";
            else if (failuresInARow == MaxConsecutiveFailures)
                cycle.Hold = "failures in a row";
            else if (await NewTextWaits(cancellationToken))
                cycle.Hold = "new text waits to be chunked";
            if (cycle.Hold != null)
                break;

            cycle.Admitted++;
            failuresInARow = await ReplayDocument(documentId, cycle, cancellationToken)
                ? 0
                : failuresInARow + 1;
        }
        return cycle;
    }

    /// <summary>
    /// Of these replaced documents, the ones whose every passage has its embedding, each with the
    /// time from its new passages to the last of their embeddings.
    /// </summary>
    public async Task<Dictionary<Guid, TimeSpan>> FindEmbedded(
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken
    )
    {
        if (documentIds.Count == 0)
            return [];
        var rows = await chunkRepository
            .GetAll()
            .Where(chunk => documentIds.Contains(chunk.DocumentId))
            .Select(chunk => new
            {
                chunk.DocumentId,
                chunk.CreationTime,
                EmbeddedAt = chunk.Embeddings.Max(embedding => (DateTime?)embedding.CreationTime),
            })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.DocumentId)
            .Where(document => document.All(row => row.EmbeddedAt != null))
            .ToDictionary(
                document => document.Key,
                document =>
                    document.Max(row => row.EmbeddedAt.Value)
                    - document.Min(row => row.CreationTime)
            );
    }

    private Task<bool> NewTextWaits(CancellationToken cancellationToken) =>
        documentRepository.GetPendingChunkDocumentIds(archive: false).AnyAsync(cancellationToken);

    // How many more documents may wait for embeddings, or why none may.
    private async Task<(string Hold, int Room)> FindRoom(CancellationToken cancellationToken)
    {
        if (await NewTextWaits(cancellationToken))
            return ("new text waits to be chunked", 0);
        foreach (var hold in holds)
        {
            if (await hold.Reason(cancellationToken) is { } reason)
                return (reason, 0);
        }

        var room = _options.MaxDocumentsAwaitingEmbedding;
        if (!embeddingConfig.Value.IsConfigured)
            return (null, room);

        // From the embedding lane's own frontier: without a floor this reads every chunk ever written.
        var state = await backfillStateRepository.GetByName(DocumentManager.EmbeddingCursorName);
        var floor = state?.Floor ?? timeProvider.GetUtcNow().UtcDateTime.AddDays(-1);
        var waiting = await chunkRepository
            .GetUnembeddedChunks(archive: false)
            .Where(chunk => chunk.CreationTime >= floor)
            .OrderBy(chunk => chunk.CreationTime)
            .Take(_options.MaxEmbeddingBacklog)
            .Select(chunk => new
            {
                chunk.DocumentId,
                // The queue stamps ChunkedAt after it cuts a document, so only a replay is later.
                Replayed = chunk.CreationTime > chunk.Document.ChunkedAt,
            })
            .ToListAsync(cancellationToken);
        if (waiting.Count >= _options.MaxEmbeddingBacklog)
            return ("embedding backlog", 0);

        room -= waiting
            .Where(chunk => chunk.Replayed)
            .Select(chunk => chunk.DocumentId)
            .Distinct()
            .Count();
        return room > 0 ? (null, room) : ("replayed documents await embeddings", 0);
    }

    // False when the document failed; it then keeps the passages it had.
    private async Task<bool> ReplayDocument(
        Guid documentId,
        ChunkReplayCycle cycle,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var document = await documentRepository.GetWithContent(documentId, cancellationToken);
            if (document == null)
            {
                cycle.LeftToOthers++;
                return true;
            }

            var contentId = document.ContentId;
            var passages = await documentProcessor.SplitDocument(document);
            var stored = await chunkRepository
                .GetAll()
                .Where(chunk => chunk.DocumentId == documentId)
                .OrderBy(chunk => chunk.Index)
                .Select(chunk => new ChunkInfo(
                    chunk.StartPosition,
                    chunk.EndPosition,
                    chunk.StartLineNumber,
                    chunk.Content
                ))
                .ToListAsync(cancellationToken);
            if (passages.Count == 0 && stored.Count > 0)
                throw new InvalidDataException(
                    "The stored text gives no passage, while the document has some."
                );
            documentRepository.ClearChangeTracker();

            await Settle(
                documentId,
                contentId,
                stored.SequenceEqual(passages) ? null : passages,
                cycle,
                cancellationToken
            );
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            cycle.Failed++;
            documentRepository.ClearChangeTracker();
            await RecordFailure(documentId, ex, cancellationToken);
            return false;
        }
        finally
        {
            documentRepository.ClearChangeTracker();
        }
    }

    // Under the document's row lock, with everything the passages were cut from read again: a text
    // replaced, reset or chunked meanwhile belongs to the writer that did it.
    private async Task Settle(
        Guid documentId,
        Guid contentId,
        List<ChunkInfo> replacement,
        ChunkReplayCycle cycle,
        CancellationToken cancellationToken
    )
    {
        using var savepoints = documentRepository.WithoutAutoSavepoints();
        await using var transaction = await documentRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var locked = Stopwatch.StartNew();
        var document = await documentRepository.GetForChunkReplay(
            documentId,
            contentId,
            cancellationToken
        );
        if (document == null)
        {
            cycle.LeftToOthers++;
            return;
        }

        if (replacement != null)
            await documentProcessor.ReplaceChunks(document, replacement, cancellationToken);
        else
            await documentProcessor.ConfirmChunks(document);
        await transaction.CommitAsync(cancellationToken);

        if (replacement == null)
        {
            cycle.Identical++;
            return;
        }
        cycle.Replaced.Add(documentId);
        cycle.ChunksWritten += replacement.Count;
        cycle.LockedFor.Add(locked.Elapsed);
    }

    private async Task RecordFailure(
        Guid documentId,
        Exception failure,
        CancellationToken cancellationToken
    )
    {
        var failedBefore = await documentRepository.PersistChunkReplayFailure(
            documentId,
            timeProvider.GetUtcNow().UtcDateTime,
            cancellationToken
        );
        // One error a document: the tries after it say nothing new.
        logger.Log(
            failedBefore ? LogLevel.Warning : LogLevel.Error,
            failure,
            "Replaying the passages of document {DocumentId} failed; it keeps the ones it has and is tried again after {Rest} days",
            documentId,
            FailureRest.TotalDays
        );
    }
}
