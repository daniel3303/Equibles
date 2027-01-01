namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// The worker keeps a creation-time frontier for new chunks and an hourly window for late commits.
/// A separate daily walk checks older chunks in id order. Only the frontier and the last completed
/// walk survive a restart, so an interrupted walk starts over without losing new work.
/// </summary>
public class BackfillCursor
{
    // Stragglers surface close behind the frontier: a long transaction committing rows whose
    // CreationTime predates an already-advanced floor, or a batch whose processing partially
    // skipped items. An hourly rescan floored at most a day back catches both through the
    // CreationTime index without touching the rest of the corpus.
    private static readonly TimeSpan BoundedRescanInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan BoundedRescanLookback = TimeSpan.FromDays(1);

    // A writer stamps CreationTime before it commits; a row committed after a rescan started can
    // predate the oldest row read since by at most this long.
    public static readonly TimeSpan BoundedRescanCommitMargin = TimeSpan.FromHours(1);

    private static readonly TimeSpan FullRescanInterval = TimeSpan.FromDays(1);
    private static readonly TimeSpan FailedFullRescanRetryInterval = TimeSpan.FromMinutes(30);

    internal int RangeSize { get; init; } = 200_000;
    internal int BatchSize { get; init; } = 1024;
    internal Guid? After { get; private set; }
    internal DateTime? WalkStartedAt { get; private set; }
    internal int Ranges { get; private set; }
    internal long Found { get; private set; }
    private DateTime? _retryAt;

    private DateTime _lastBoundedScanUtc = DateTime.MinValue;

    // Oldest row any batch read since the last bounded rescan read its window, which bounds every
    // row a batch skipped since; unknown until this process runs one, so the first looks back in full.
    private DateTime? _oldestReadSinceBoundedRescan;

    /// <summary>The BackfillState row key this cursor hydrates from and persists to.</summary>
    public string Name { get; }

    /// <summary>True once <see cref="Hydrate"/> ran; the manager hydrates on first use per process.</summary>
    public bool IsHydrated { get; private set; }

    /// <summary>Inclusive creation-time bound, initialized when the first walk starts.</summary>
    public DateTime? Floor { get; private set; }

    /// <summary>When the last daily walk finished, in UTC.</summary>
    public DateTime? LastFullRescanAt { get; private set; }

    /// <summary>
    /// Lower bound of the bounded rescan <see cref="TryStartBoundedRescan"/> last admitted: the
    /// oldest row read since the previous one, less <see cref="BoundedRescanCommitMargin"/>, and
    /// never more than <see cref="BoundedRescanLookback"/> behind the floor.
    /// </summary>
    public DateTime? BoundedRescanFloor { get; private set; }

    public BackfillCursor(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Seeds the floor and full-rescan stamp from the persisted BackfillState row. The first
    /// call wins; later calls are ignored so live cursor state is never regressed by a stale
    /// re-read.
    /// </summary>
    public void Hydrate(DateTime? floor, DateTime? lastFullRescanAt)
    {
        if (IsHydrated)
            return;

        IsHydrated = true;
        Floor = floor;
        LastFullRescanAt = lastFullRescanAt;
    }

    /// <summary>Moves the frontier to the newest CreationTime the current batch reached.</summary>
    public void Advance(DateTime lastBatchCreationTime)
    {
        Floor = lastBatchCreationTime;
    }

    /// <summary>
    /// Records the oldest CreationTime of a batch about to be processed: any row it leaves
    /// unprocessed, through a skip or a fault, stays there for the next bounded rescan to find.
    /// </summary>
    public void NoteRead(DateTime firstBatchCreationTime)
    {
        if (_oldestReadSinceBoundedRescan is { } oldest && firstBatchCreationTime < oldest)
            _oldestReadSinceBoundedRescan = firstBatchCreationTime;
    }

    /// <summary>
    /// Records that the admitted bounded rescan read its window, so the next one starts from the
    /// current floor; a rescan whose query faulted never calls this and stays due from the same floor.
    /// </summary>
    public void CompleteBoundedRescan()
    {
        _oldestReadSinceBoundedRescan = Floor;
    }

    /// <summary>
    /// Rate-limits the bounded straggler rescan (a query floored at <see cref="BoundedRescanFloor"/>,
    /// set here) to one per interval. False when still rate-limited or when there is no floor to
    /// bound from — a floorless cursor has never processed anything, so only the full scan
    /// applies. The floor itself is left untouched: a rescan that finds stragglers moves it back
    /// via <see cref="Advance"/>, and the floored path then works itself forward again.
    /// </summary>
    public bool TryStartBoundedRescan(DateTime utcNow)
    {
        if (Floor is null)
            return false;

        if (utcNow - _lastBoundedScanUtc < BoundedRescanInterval)
            return false;

        _lastBoundedScanUtc = utcNow;
        var lookback = Floor.Value - BoundedRescanLookback;
        BoundedRescanFloor =
            _oldestReadSinceBoundedRescan is { } oldest
            && oldest - BoundedRescanCommitMargin > lookback
                ? oldest - BoundedRescanCommitMargin
                : lookback;
        return true;
    }

    public bool TryStartFullRescan(DateTime utcNow)
    {
        if (WalkStartedAt.HasValue)
            return _retryAt is null || utcNow >= _retryAt;

        if (Floor is null)
        {
            // A legacy timestamp without a frontier proves only that a scan started.
            // Persisting it with the new floor would suppress a restart mid-walk.
            LastFullRescanAt = null;
            Floor = utcNow - BoundedRescanCommitMargin;
        }
        else if (LastFullRescanAt is { } last && utcNow - last < FullRescanInterval)
            return false;

        WalkStartedAt = utcNow;
        Ranges = 0;
        Found = 0;
        return true;
    }

    internal bool PauseAfterFailure(DateTime utcNow)
    {
        var firstFailure = !_retryAt.HasValue;
        _retryAt = utcNow + FailedFullRescanRetryInterval;
        return firstFailure;
    }

    internal void AdvanceRange(Guid? after, int found)
    {
        After = after;
        Ranges++;
        Found += found;
        _retryAt = null;
    }

    internal void CompleteFullRescan(DateTime utcNow)
    {
        LastFullRescanAt = utcNow;
        WalkStartedAt = null;
        After = null;
        _retryAt = null;
    }
}
