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
/// Holds the passages of chunked documents against the ones today's chunker cuts from their stored
/// text. Passages that say what the text does not are replaced; ones cut elsewhere than today keep
/// their place unless a setting admits them. The old passages stay searchable until the new ones
/// commit, and <see cref="Document.ChunkedAt"/> stays as it was: other lanes read a new value there
/// as new text, and this text has not changed.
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

    // This many in a row are a store that does not answer or a chunker at fault, not the documents.
    private const int MaxConsecutiveFailures = 3;

    private const int PageSize = 100;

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

        var room = await FindRoom(cancellationToken);
        if (room.Hold != null)
        {
            cycle.Hold = room.Hold;
            return cycle;
        }

        var failuresInARow = 0;
        foreach (var (form, version) in Walk())
        {
            while (true)
            {
                var pending = await documentRepository
                    .GetPendingChunkReplay(
                        form,
                        version,
                        timeProvider.GetUtcNow().UtcDateTime - FailureRest
                    )
                    // Every other outcome takes its document out of this selection.
                    .Where(document => !cycle.LeftToOthers.Contains(document.Id))
                    .Take(PageSize)
                    .Select(document => document.Id)
                    .ToListAsync(cancellationToken);

                foreach (var documentId in pending)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    cycle.Hold = await FindHold(cycle, room, chunkAllowance, failuresInARow);
                    if (cycle.Hold != null)
                        return cycle;

                    cycle.Form = form.Value;
                    failuresInARow = await ReplayDocument(documentId, cycle, cancellationToken)
                        ? 0
                        : failuresInARow + 1;
                }
                if (pending.Count < PageSize)
                    break;
            }
        }
        return cycle;

        // Each bound is looked at before a document, so a cycle passes it by one document at most.
        async Task<string> FindHold(
            ChunkReplayCycle soFar,
            Room given,
            int allowance,
            int failures
        ) =>
            soFar.ChunksWritten >= allowance ? "hourly pace"
            : soFar.ChunksWritten >= given.Chunks ? "embedding backlog"
            : soFar.Replaced.Count >= given.Documents ? "replaced documents await embeddings"
            : soFar.PassagesCompared >= _options.MaxPassagesPerCycle ? "passages compared"
            : failures == MaxConsecutiveFailures ? "failures in a row"
            : await NewTextWaits(cancellationToken) ? "new text waits to be chunked"
            : null;
    }

    // Documents never compared with this chunker first, form after form; then, where admitted, the
    // ones that differ from it by their cuts alone.
    private IEnumerable<(DocumentType Form, int Version)> Walk()
    {
        var forms = _options
            .FormOrder.Select(DocumentType.FromValue)
            .Where(form => form != null)
            .Concat(DocumentType.GetAll().OrderBy(form => form.Value, StringComparer.Ordinal))
            .Distinct()
            .ToList();
        var walk = forms.SelectMany(form =>
            Enumerable.Range(0, Document.OtherCutsChunkerVersion).Select(version => (form, version))
        );
        return _options.ReplaceOtherCuts
            ? walk.Concat(forms.Select(form => (form, Document.OtherCutsChunkerVersion)))
            : walk;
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

    // How many more documents and chunks may wait for embeddings, or why none may.
    private sealed record Room(string Hold, int Documents = 0, int Chunks = 0);

    private async Task<Room> FindRoom(CancellationToken cancellationToken)
    {
        if (await NewTextWaits(cancellationToken))
            return new Room("new text waits to be chunked");
        foreach (var hold in holds)
        {
            if (await hold.Reason(cancellationToken) is { } reason)
                return new Room(reason);
        }

        if (!embeddingConfig.Value.IsConfigured)
            return new Room(null, _options.MaxDocumentsAwaitingEmbedding, int.MaxValue);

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
            return new Room("embedding backlog");

        var replayed = waiting
            .Where(chunk => chunk.Replayed)
            .Select(chunk => chunk.DocumentId)
            .Distinct()
            .Count();
        return replayed < _options.MaxDocumentsAwaitingEmbedding
            ? new Room(
                null,
                _options.MaxDocumentsAwaitingEmbedding - replayed,
                _options.MaxEmbeddingBacklog - waiting.Count
            )
            : new Room("replaced documents await embeddings");
    }

    // False when the document failed or was refused; it then keeps the passages it had.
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
                cycle.LeftToOthers.Add(documentId);
                return true;
            }

            var contentId = document.ContentId;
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
            var comparison = await documentProcessor.CompareChunks(document, stored);
            documentRepository.ClearChangeTracker();
            cycle.Compared++;
            cycle.PassagesCompared += Math.Max(stored.Count, comparison.Passages.Count);

            var replaces =
                comparison.Difference == ChunkDifference.Damaged
                || (
                    comparison.Difference == ChunkDifference.CutPoints && _options.ReplaceOtherCuts
                );
            if (replaces && comparison.Fault is { } fault)
            {
                cycle.Refused++;
                await RecordFailure(documentId, new InvalidDataException(fault), cancellationToken);
                return false;
            }

            await Settle(documentId, contentId, comparison, replaces, cycle, cancellationToken);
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
        ChunkComparison comparison,
        bool replaces,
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
            cycle.LeftToOthers.Add(documentId);
            return;
        }

        var differs = comparison.Difference != ChunkDifference.None;
        if (replaces)
            await documentProcessor.ReplaceChunks(document, comparison.Passages, cancellationToken);
        else
            await documentProcessor.KeepChunks(
                document,
                differs ? Document.OtherCutsChunkerVersion : Document.CurrentChunkerVersion
            );
        await transaction.CommitAsync(cancellationToken);

        if (!replaces)
        {
            if (differs)
                cycle.Waiting++;
            else
                cycle.Identical++;
            return;
        }
        if (comparison.Difference == ChunkDifference.Damaged)
            cycle.ReplacedDamaged++;
        else
            cycle.ReplacedOtherCuts++;
        cycle.Replaced.Add(documentId);
        cycle.ChunksWritten += comparison.Passages.Count;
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
            "Replaying the passages of document {DocumentId} failed: {Reason} It keeps the ones it has and is tried again after {Rest} days",
            documentId,
            failure.Message,
            FailureRest.TotalDays
        );
    }
}
