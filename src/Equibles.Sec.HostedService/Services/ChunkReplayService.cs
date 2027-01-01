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
/// <para>
/// A chunked document without any passage stays without: a host may remove the passages of a text
/// that must no longer be found and keep <see cref="Document.ChunkedAt"/>, so that nothing cuts it
/// again. Passages lost by accident look the same and are not this pass's to repair.
/// </para>
/// </summary>
public class ChunkReplayService(
    DocumentRepository documentRepository,
    ChunkRepository chunkRepository,
    EmbeddingRepository embeddingRepository,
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

    private const string AwaitsEmbeddings = "replaced documents await embeddings";

    private readonly ChunkReplayOptions _options = options.Value;

    public async Task<ChunkReplayCycle> Replay(
        int chunkAllowance,
        CancellationToken cancellationToken
    )
    {
        var cycle = new ChunkReplayCycle
        {
            AwaitingEmbedding = await SettleAwaitingEmbedding(cancellationToken),
        };
        if (chunkAllowance <= 0)
        {
            cycle.Hold = "hourly pace";
            return cycle;
        }

        var room = await FindRoom(cycle.AwaitingEmbedding, cancellationToken);
        if (room.Hold != null)
        {
            return await End(room.Hold);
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
                    var hold = await FindHold(cycle, room, chunkAllowance, failuresInARow);
                    if (hold != null)
                        return await End(hold);

                    cycle.Form = form.Value;
                    failuresInARow = await ReplayDocument(documentId, cycle, cancellationToken)
                        ? 0
                        : failuresInARow + 1;
                    if (cycle.Hold != null)
                        return cycle;
                }
                if (pending.Count < PageSize)
                    break;
            }
        }
        return cycle;

        // A passage that can never be embedded keeps its document marked for good, so the age of the
        // oldest mark tells such a hold from an ordinary wait.
        async Task<ChunkReplayCycle> End(string hold)
        {
            cycle.Hold = hold;
            if (hold == AwaitsEmbeddings)
                cycle.OldestAwaitingSince = await documentRepository
                    .GetAwaitingChunkReplayEmbedding()
                    .MinAsync(
                        document => document.ChunkReplayAwaitingEmbeddingAt,
                        cancellationToken
                    );
            return cycle;
        }

        // Each bound is looked at before a document, so a cycle passes it by one document at most.
        async Task<string> FindHold(
            ChunkReplayCycle soFar,
            Room given,
            int allowance,
            int failures
        ) =>
            soFar.ChunksWritten >= allowance ? "hourly pace"
            : soFar.ChunksWritten >= given.Chunks ? "embedding backlog"
            : soFar.Replaced.Count >= given.Documents ? AwaitsEmbeddings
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

    // A hold that cannot answer holds: it may stand for something that needs what a replacement uses.
    // Its failure is nobody else's, so it neither fails the document at hand nor the cycle.
    private async Task<string> FindHostHold(CancellationToken cancellationToken)
    {
        foreach (var hold in holds)
        {
            try
            {
                if (await hold.Reason(cancellationToken) is { } reason)
                    return reason;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(
                    ex,
                    "The chunk replay writes nothing: {HoldType} could not say whether it holds",
                    hold.GetType().Name
                );
                return "a host hold could not answer";
            }
        }
        return null;
    }

    // The mark on the document is the count: it is written with the replacement and only this takes
    // it off again, however long that takes and wherever the embedding lane's own walk stands.
    private async Task<int> SettleAwaitingEmbedding(CancellationToken cancellationToken)
    {
        var awaiting = documentRepository.GetAwaitingChunkReplayEmbedding();
        var marked = await awaiting
            .OrderBy(document => document.Id)
            .Take(_options.MaxDocumentsAwaitingEmbedding)
            .Select(document => document.Id)
            .ToListAsync(cancellationToken);
        if (marked.Count > 0)
            await documentRepository.ClearSettledChunkReplayEmbedding(marked, cancellationToken);
        return await awaiting.CountAsync(cancellationToken);
    }

    // How many more documents and chunks may wait for embeddings, or why none may.
    private sealed record Room(string Hold, int Documents = 0, int Chunks = 0);

    private async Task<Room> FindRoom(int awaitingEmbedding, CancellationToken cancellationToken)
    {
        if (await NewTextWaits(cancellationToken))
            return new Room("new text waits to be chunked");
        if (await FindHostHold(cancellationToken) is { } reason)
            return new Room(reason);

        if (!embeddingConfig.Value.IsConfigured)
        {
            // A replacement drops the embeddings of the old passages, and no lane would make new ones.
            // In the order of the key: one probe of its index, whatever the table's size.
            var stored = await embeddingRepository
                .GetAll()
                .OrderBy(embedding => embedding.Id)
                .Select(embedding => (Guid?)embedding.Id)
                .FirstOrDefaultAsync(cancellationToken);
            return stored == null
                ? new Room(null, int.MaxValue, int.MaxValue)
                : new Room("stored embeddings could not be made again");
        }

        var documents = _options.MaxDocumentsAwaitingEmbedding - awaitingEmbedding;
        if (documents <= 0)
            return new Room(AwaitsEmbeddings);

        // From the embedding lane's own frontier: without a floor this reads every chunk ever written.
        var state = await backfillStateRepository.GetByName(DocumentManager.EmbeddingCursorName);
        var floor = state?.Floor ?? timeProvider.GetUtcNow().UtcDateTime.AddDays(-1);
        var waiting = await chunkRepository
            .GetUnembeddedChunks(archive: false)
            .Where(chunk => chunk.CreationTime >= floor)
            .OrderBy(chunk => chunk.CreationTime)
            .Take(_options.MaxEmbeddingBacklog)
            .CountAsync(cancellationToken);
        return waiting < _options.MaxEmbeddingBacklog
            ? new Room(null, documents, _options.MaxEmbeddingBacklog - waiting)
            : new Room("embedding backlog");
    }

    private sealed class Attempt
    {
        /// <summary>From here on an exception does not tell whether the document was written.</summary>
        public bool CommitSent { get; set; }
    }

    // False when the document failed or was refused; it then keeps the passages it had.
    private async Task<bool> ReplayDocument(
        Guid documentId,
        ChunkReplayCycle cycle,
        CancellationToken cancellationToken
    )
    {
        var attempt = new Attempt();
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
                .Select(chunk => new
                {
                    chunk.Id,
                    Passage = new ChunkInfo(
                        chunk.StartPosition,
                        chunk.EndPosition,
                        chunk.StartLineNumber,
                        chunk.Content
                    ),
                })
                .ToListAsync(cancellationToken);
            var storedIds = stored.Select(chunk => chunk.Id).ToList();
            if (stored.Count == 0)
            {
                documentRepository.ClearChangeTracker();
                await Settle(
                    documentId,
                    contentId,
                    storedIds,
                    null,
                    false,
                    cycle,
                    attempt,
                    cancellationToken
                );
                return true;
            }

            var comparison = await documentProcessor.CompareChunks(
                document,
                stored.Select(chunk => chunk.Passage).ToList()
            );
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

            // A long cycle outlives the answer it began with, and only a replacement takes what a host
            // holds back for. The document stays selected for the next cycle.
            if (replaces && await FindHostHold(cancellationToken) is { } reason)
            {
                cycle.Hold = reason;
                return true;
            }

            await Settle(
                documentId,
                contentId,
                storedIds,
                comparison,
                replaces,
                cycle,
                attempt,
                cancellationToken
            );
            return true;
        }
        catch (Exception ex) when (attempt.CommitSent && !cancellationToken.IsCancellationRequested)
        {
            // The document is either written and marked or still selected. Going on would admit more on
            // a count that may lack it; the next cycle reads the marks again.
            logger.LogWarning(
                ex,
                "The outcome of committing document {DocumentId} is unknown; the chunk replay ends its cycle",
                documentId
            );
            cycle.Hold = "the outcome of a commit is unknown";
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
    // replaced, reset or chunked meanwhile belongs to the writer that did it. Without a comparison the
    // document had no passage when it was read.
    private async Task Settle(
        Guid documentId,
        Guid contentId,
        IReadOnlyCollection<Guid> storedIds,
        ChunkComparison comparison,
        bool replaces,
        ChunkReplayCycle cycle,
        Attempt attempt,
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

        if (comparison == null || replaces)
        {
            // Asked in statements of their own, begun with the lock held: the one that took the lock
            // may have begun before a removal committed.
            var current = await chunkRepository.LockByDocument(documentId, cancellationToken);
            var hasPassages =
                current.Count > 0
                || await chunkRepository
                    .GetAll()
                    .AnyAsync(chunk => chunk.DocumentId == documentId, cancellationToken);
            if (!hasPassages)
            {
                await documentProcessor.KeepChunks(document, Document.CurrentChunkerVersion);
                attempt.CommitSent = true;
                await transaction.CommitAsync(cancellationToken);
                cycle.WithoutPassages++;
                return;
            }
            // Today's passages cover the whole text, so they would give back one that was removed, or
            // is being removed, since the stored ones were compared.
            if (comparison == null || !current.ToHashSet().SetEquals(storedIds))
            {
                cycle.LeftToOthers.Add(documentId);
                return;
            }
        }

        var differs = comparison.Difference != ChunkDifference.None;
        var awaitsEmbedding = replaces && embeddingConfig.Value.IsConfigured;
        if (replaces)
        {
            document.ChunkReplayAwaitingEmbeddingAt = awaitsEmbedding
                ? timeProvider.GetUtcNow().UtcDateTime
                : null;
            await documentProcessor.ReplaceChunks(document, comparison.Passages, cancellationToken);
        }
        else
            await documentProcessor.KeepChunks(
                document,
                differs ? Document.OtherCutsChunkerVersion : Document.CurrentChunkerVersion
            );
        attempt.CommitSent = true;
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
        if (awaitsEmbedding)
            cycle.AwaitingEmbedding++;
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
