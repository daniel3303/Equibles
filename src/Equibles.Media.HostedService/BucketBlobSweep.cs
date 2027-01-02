using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Equibles.Data;
using Equibles.Media.BusinessLogic.Storage;
using Equibles.Media.BusinessLogic.Storage.Objects;
using Equibles.Media.Data.Models;
using Equibles.Media.HostedService.Configuration;
using Equibles.Media.HostedService.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Equibles.Media.HostedService;

/// <summary>
/// The deletion sweep's stages on a bucket that keeps versions, where the bucket itself does
/// what the trash folder does on disk:
///
///   1. Queue: as on disk, but an unreferenced blob is trashed by a removal the bucket can undo
///      (its bytes stay as an earlier version), then references are re-checked and the blob
///      restored if a row appeared in the gap.
///   2. Restore: every run lists the whole bucket and restores each trashed blob a row names,
///      which covers a row that committed after the re-check. It stands in for the purge's last
///      reference check: the bytes go only when the bucket's own expiry rule removes old
///      versions, so that rule's delay is the time a restore has.
///   3. Reconciliation: the same listing diffs one seventh of the shard space against the
///      database and trashes unreferenced blobs past the grace window.
///
/// A deletion queued inside the grace window keeps a live blob from being trashed by either
/// stage, but never restores a trashed one (<see cref="BlobDeletionGuard"/>).
///
/// Nothing here removes bytes for good, and the sweep refuses to run on a bucket that keeps no
/// versions. Progress is saved in the bucket, so a restarted worker resumes after the last key
/// it finished.
/// </summary>
internal partial class BucketBlobSweep
{
    // Not the disk sweep's file name: a bucket filled from a copy of the disk root could carry
    // that file along, and its position is a folder path that means nothing here.
    internal const string StateKey = ".bucket-sweep-state.json";
    private const int ReconciliationSlots = 7;

    // A run still open after this long is not restoring what rows name, while the bucket's
    // expiry rule keeps counting down on every trashed blob.
    private static readonly TimeSpan OverdueRun = TimeSpan.FromDays(3);

    // How many listed keys are checked against the database, and settled, at a time.
    internal int QueryChunkSize { get; init; } = 2000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IObjectStore _objects;
    private readonly BlobSweepOptions _options;
    private readonly int _graceHours;
    private readonly TimeSpan _checkpointInterval;
    private readonly ILogger _logger;

    // The first check of this run's listing that got no answer on whether a blob may be trashed.
    private Exception _undecidedFailure;

    public BucketBlobSweep(
        IObjectStore objects,
        BlobSweepOptions options,
        int graceHours,
        TimeSpan checkpointInterval,
        ILogger logger
    )
    {
        _objects = objects;
        _options = options;
        _graceHours = graceHours;
        _checkpointInterval = checkpointInterval;
        _logger = logger;
    }

    // <tier>/sha256/<hash[0:2]>/<hash[2:4]>/<hash>: the only keys the sweep ever touches.
    [GeneratedRegex(
        "^([a-z0-9-]+)/sha256/([0-9a-f]{2})/([0-9a-f]{2})/(([0-9a-f]{2})([0-9a-f]{2})[0-9a-f]{60})$"
    )]
    private static partial Regex BlobKey();

    public async Task<BlobSweepState> LoadState(CancellationToken cancellationToken)
    {
        try
        {
            return JsonSerializer.Deserialize<BlobSweepState>(
                    await _objects.Get(StateKey, cancellationToken),
                    JsonOptions
                ) ?? new BlobSweepState();
        }
        catch (FileNotFoundException)
        {
            return new BlobSweepState();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                ex,
                "Blob sweep state {Key} is unreadable; the sweep starts a fresh run",
                StateKey
            );
            return new BlobSweepState();
        }
    }

    public async Task<(int Trashed, int Restored)> SweepOnce(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyList<IBlobReferenceChecker> checkers,
        CancellationToken cancellationToken
    )
    {
        if (!await _objects.KeepsVersions(cancellationToken))
        {
            throw new InvalidOperationException(
                "The bucket keeps no versions, so a removal could not be undone; the blob sweep removes nothing until versioning is on."
            );
        }

        var now = DateTime.UtcNow;
        var graceCutoff = now.AddHours(-_graceHours);
        var guard = new BlobDeletionGuard(dbContext, checkers, graceCutoff);
        _undecidedFailure = null;
        var queued = 0;
        var restored = 0;
        Exception queueFailure = null;
        try
        {
            (queued, restored) = await SweepQueue(dbContext, guard, graceCutoff, cancellationToken);
        }
        catch (Exception ex) when (!IsShutdown(ex, cancellationToken))
        {
            // The listing below is what restores a trashed blob a row names, and the bucket
            // expires trashed blobs on its own clock: a queue that cannot be worked must not
            // hold the restores back. The failure is thrown once they have run, and logged here
            // in case the listing fails first.
            _logger.LogError(
                ex,
                "The blob sweep's deletion queue could not be worked; restoring what rows name first"
            );
            queueFailure = ex;
        }

        var state = await LoadState(cancellationToken);
        if (state.Run == null)
        {
            state.Run = new BlobSweepRun
            {
                StartedAt = now,
                Slot = state.LastSlot is { } lastSlot
                    ? (lastSlot + 1) % ReconciliationSlots
                    : (int)now.DayOfWeek,
                Phase = BlobSweepPhase.Reconcile,
            };
            _logger.LogInformation(
                "Blob sweep starting a run on reconciliation slot {Slot}",
                state.Run.Slot
            );
        }
        else
        {
            _logger.LogInformation(
                "Blob sweep resuming the run started {StartedAt:o} after {Position}",
                state.Run.StartedAt,
                state.Run.Position ?? "(start)"
            );
            if (now - state.Run.StartedAt > OverdueRun)
            {
                _logger.LogWarning(
                    "The blob sweep's run started {StartedAt:o} has not finished; trashed blobs past {Position} that a row names are not being restored, and the bucket's expiry rule will purge them",
                    state.Run.StartedAt,
                    state.Run.Position ?? "(start)"
                );
            }
        }

        await SaveState(state, cancellationToken);
        int reconciled;
        int listRestored;
        try
        {
            (reconciled, listRestored) = await SweepListing(
                guard,
                state,
                graceCutoff,
                cancellationToken
            );
        }
        catch
        {
            await TrySaveState(state);
            throw;
        }

        state.LastCompletedAt = DateTime.UtcNow;
        state.LastSlot = state.Run.Slot;
        state.Run = null;
        await SaveState(state, cancellationToken);

        if (queueFailure != null)
        {
            throw new InvalidOperationException(
                "The blob sweep's listing finished, but its deletion queue could not be worked.",
                queueFailure
            );
        }

        if (_undecidedFailure != null)
        {
            throw new InvalidOperationException(
                "The blob sweep's listing finished, but it kept blobs it could not check against the database.",
                _undecidedFailure
            );
        }

        _logger.LogInformation(
            "Blob sweep done: {Trashed} queued blob(s) trashed, {Reconciled} reconciled "
                + "blob(s) trashed, {Restored} restored",
            queued,
            reconciled,
            restored + listRestored
        );
        return (queued + reconciled, restored + listRestored);
    }

    private async Task<(int Trashed, int Restored)> SweepQueue(
        EquiblesFinancialDbContext dbContext,
        BlobDeletionGuard guard,
        DateTime graceCutoff,
        CancellationToken cancellationToken
    )
    {
        var due = await dbContext
            .Set<PendingBlobDeletion>()
            .Where(p => p.QueuedAt < graceCutoff)
            .ToListAsync(cancellationToken);
        var trashed = 0;
        var restored = 0;
        foreach (var group in due.GroupBy(p => p.ContentHash))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!await guard.IsProtected(group.Key, cancellationToken))
            {
                foreach (var key in group.Select(p => p.RelativePath).Distinct())
                {
                    // A queue row whose path does not hold its own hash would have one blob
                    // judged by another's references.
                    if (HashOf(key) != group.Key)
                    {
                        _logger.LogWarning(
                            "Refusing to trash {Key}: it is not the blob path of its queued hash",
                            key
                        );
                        continue;
                    }

                    if (await _objects.Length(key, cancellationToken) == null)
                    {
                        continue;
                    }

                    if (
                        await TrashUnlessProtected(
                            key,
                            () => guard.IsProtected(group.Key, cancellationToken),
                            cancellationToken
                        )
                    )
                    {
                        trashed++;
                    }
                    else
                    {
                        restored++;
                    }
                }
            }

            // A newer entry for the same bytes decides when they go. The expired ones wait for it:
            // each may name a path of another tier that the newer one does not.
            if (!await guard.IsInGrace(group.Key, cancellationToken))
            {
                dbContext.RemoveRange(group);
            }
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return (trashed, restored);
    }

    private async Task<(int Trashed, int Restored)> SweepListing(
        BlobDeletionGuard guard,
        BlobSweepState state,
        DateTime graceCutoff,
        CancellationToken cancellationToken
    )
    {
        var slot = state.Run.Slot;
        var trashed = 0;
        var restored = 0;
        var lastSave = DateTime.UtcNow;
        var chunk = new List<(StoredObject Entry, string Hash)>(QueryChunkSize);
        string lastKey = null;

        async Task Settle()
        {
            var (chunkTrashed, chunkRestored) = await SweepChunk(guard, chunk, cancellationToken);
            trashed += chunkTrashed;
            restored += chunkRestored;
            chunk.Clear();
            state.Run.Position = lastKey;
            if (DateTime.UtcNow - lastSave >= _checkpointInterval)
            {
                await SaveState(state, cancellationToken);
                lastSave = DateTime.UtcNow;
            }
        }

        var listed = 0;

        await foreach (
            var entry in _objects.ListWithTrashed(
                prefix: null,
                startAfter: state.Run.Position,
                cancellationToken
            )
        )
        {
            lastKey = entry.Key;
            var hash = HashOf(entry.Key);
            // A trashed blob is always checked for a row that names it; a live one only in this
            // run's slice of the shard space, once it is old enough that any row that owns it has
            // long committed.
            if (
                hash != null
                && (
                    entry.Trashed
                    || (IsReconciled(entry.Key, slot) && entry.LastModifiedUtc < graceCutoff)
                )
            )
            {
                chunk.Add((entry, hash));
            }

            // A stretch with nothing to check still moves the saved position on.
            if (
                chunk.Count >= QueryChunkSize
                || (
                    ++listed % QueryChunkSize == 0
                    && DateTime.UtcNow - lastSave >= _checkpointInterval
                )
            )
            {
                await Settle();
            }
        }

        await Settle();
        return (trashed, restored);
    }

    private async Task<(int Trashed, int Restored)> SweepChunk(
        BlobDeletionGuard guard,
        IReadOnlyList<(StoredObject Entry, string Hash)> chunk,
        CancellationToken cancellationToken
    )
    {
        if (chunk.Count == 0)
        {
            return (0, 0);
        }

        var referenced = await guard.GetReferenced(
            chunk.Select(c => c.Hash).Distinct().ToList(),
            cancellationToken
        );
        var restored = 0;
        foreach (var (entry, hash) in chunk.Where(c => c.Entry.Trashed))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (referenced.Contains(hash) && await Restore(entry.Key, cancellationToken))
            {
                restored++;
            }
        }

        var unreferenced = chunk
            .Where(c => !c.Entry.Trashed && !referenced.Contains(c.Hash))
            .ToList();
        HashSet<string> inGrace;
        try
        {
            inGrace = await guard.GetInGrace(
                unreferenced.Select(c => c.Hash).Distinct().ToList(),
                cancellationToken
            );
        }
        catch (Exception ex) when (!IsShutdown(ex, cancellationToken))
        {
            NoteUndecided(ex);
            return (0, restored);
        }

        var trashed = 0;
        foreach (var (entry, hash) in unreferenced.Where(c => !inGrace.Contains(c.Hash)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A batch takes a while to settle, so its answer may be old by now.
            if (
                !await IsProtectedOrUndecided(guard, hash, cancellationToken)
                && await TrashUnlessProtected(
                    entry.Key,
                    () => IsProtectedOrUndecided(guard, hash, cancellationToken),
                    cancellationToken
                )
            )
            {
                trashed++;
            }
        }

        return (trashed, restored);
    }

    // The listing is what restores a trashed blob a row names, so a check that gets no answer
    // keeps its blob and lets the listing go on; the failure is thrown once it has finished.
    private async Task<bool> IsProtectedOrUndecided(
        BlobDeletionGuard guard,
        string hash,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await guard.IsProtected(hash, cancellationToken);
        }
        catch (Exception ex) when (!IsShutdown(ex, cancellationToken))
        {
            NoteUndecided(ex);
            return true;
        }
    }

    // A lookup that times out also throws OperationCanceledException; only the sweep's own stop
    // may end the restores early.
    private static bool IsShutdown(Exception ex, CancellationToken cancellationToken) =>
        ex is OperationCanceledException && cancellationToken.IsCancellationRequested;

    private void NoteUndecided(Exception ex)
    {
        if (_undecidedFailure != null)
        {
            return;
        }

        _undecidedFailure = ex;
        _logger.LogError(
            ex,
            "The blob sweep could not check whether a blob may be trashed; it keeps every such blob and goes on restoring what rows name"
        );
    }

    // A row, or a row and its queued deletion, may commit between the check and the removal (an
    // identical save that saw the object and so uploaded nothing). The removal makes later saves
    // upload afresh; the re-check restores the blob for the save that raced it, and so does a
    // re-check that fails or is stopped. True when the blob stayed trashed.
    private async Task<bool> TrashUnlessProtected(
        string key,
        Func<Task<bool>> isProtected,
        CancellationToken cancellationToken
    )
    {
        await _objects.Trash(key, cancellationToken);
        var keep = true;
        try
        {
            keep = await isProtected();
        }
        finally
        {
            if (keep)
            {
                await Restore(key, CancellationToken.None);
            }
        }

        return !keep;
    }

    private async Task<bool> Restore(string key, CancellationToken cancellationToken)
    {
        if (await _objects.Restore(key, cancellationToken))
        {
            _logger.LogInformation("Restored blob {Key}", key);
            return true;
        }

        _logger.LogError(
            "Blob {Key} must be kept but the bucket holds no version of it to restore",
            key
        );
        return false;
    }

    private bool IsReconciled(string key, int slot)
    {
        if (!_options.ReconciliationEnabled)
        {
            return false;
        }

        var match = BlobKey().Match(key);
        var tier = match.Groups[1].Value;
        return (
                tier == FileStorageTiers.Blob
                || (tier == FileStorageTiers.Audio && _options.ReconciliationIncludesAudioTier)
            )
            && Convert.ToInt32(match.Groups[2].Value, 16) % ReconciliationSlots == slot;
    }

    /// <summary>The content hash a blob key holds, or null when the key is not a blob's.</summary>
    internal static string HashOf(string key)
    {
        var match = key == null ? Match.Empty : BlobKey().Match(key);
        return
            match.Success
            && match.Groups[2].Value == match.Groups[5].Value
            && match.Groups[3].Value == match.Groups[6].Value
            ? ContentAddressedPath.HashPrefix + match.Groups[4].Value
            : null;
    }

    // An interrupted run keeps the position it reached; the stop that interrupted it must not
    // also cancel the save.
    private async Task TrySaveState(BlobSweepState state)
    {
        try
        {
            await SaveState(state, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not save the blob sweep's progress");
        }
    }

    private Task SaveState(BlobSweepState state, CancellationToken cancellationToken) =>
        _objects.Put(
            StateKey,
            JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions),
            cancellationToken
        );
}
