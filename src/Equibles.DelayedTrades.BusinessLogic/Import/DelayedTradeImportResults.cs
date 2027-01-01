using Equibles.DelayedTrades.Data.Models;

namespace Equibles.DelayedTrades.BusinessLogic.Import;

public enum DelayedTradeIntradayOutcome
{
    NoSession,
    Updated,
    NothingMatched,
}

public sealed record DelayedTradeIntradayResult(
    DelayedTradeIntradayOutcome Outcome,
    DateOnly? SessionDate,
    int PrintCount,
    int MatchedListings,
    int UnmatchedKeys,
    int DroppedAsFresh,
    int RowsWritten
)
{
    /// <summary>The companion files this read did not read; their lines kept their readings.</summary>
    public IReadOnlyList<DelayedTradeUnreadFile> UnreadFiles { get; init; } = [];

    public bool IsWhole => UnreadFiles.Count == 0;

    /// <summary>Whether the closing auction's prints had aged past the publication delay on this poll.</summary>
    public bool IsSessionComplete { get; init; }

    /// <summary>
    /// Whether this poll's file was kept on local disk as the closing session. It is kept before any reading or ledger row
    /// is saved, so a poll that fails after it still leaves the session on disk.
    /// </summary>
    public bool KeptClosingSnapshot { get; init; }

    /// <summary>Kept closing-session dates pruned past retention during this poll.</summary>
    public IReadOnlyList<DateOnly> ExpiredClosingSessions { get; init; } = [];
}

public sealed record DelayedTradeFallbackEntry(
    DateOnly SessionDate,
    DelayedTradeSettleResult Result,
    bool KeptFileMissing,
    Exception Error = null
);

public enum DelayedTradeSettleOutcome
{
    NoSession,
    AlreadyImported,
    Imported,
    Rederived,

    // Nothing matched or a write failed: the partition stays unmarked and the next attempt retries the whole session.
    Refused,
}

public sealed record DelayedTradeSettleResult(
    DelayedTradeSettleOutcome Outcome,
    DateOnly? SessionDate,
    DelayedTradeImportPartition Partition,
    string Refusal
)
{
    /// <summary>The session sinks that threw on this session; the settle itself stands.</summary>
    public IReadOnlyList<DelayedTradeSinkFailure> SinkFailures { get; init; } = [];

    /// <summary>
    /// The companion files the session was settled without. The rest of the session stands and is marked; the
    /// marker counts them (<see cref="DelayedTradeImportPartition.UnreadFileCount"/>), so the next settle derives
    /// the session again once they read.
    /// </summary>
    public IReadOnlyList<DelayedTradeUnreadFile> UnreadFiles { get; init; } = [];

    public bool IsWhole => UnreadFiles.Count == 0;
}

public sealed record DelayedTradeSinkFailure(string Sink, Exception Exception);

public enum DelayedTradeDeliveryLoss
{
    // The kept file is offered again.
    None,

    // No sink took it while it was retained, nor on a last offer after that.
    Expired,

    // The kept file no longer reads back as the bytes its marker names.
    Damaged,
}

/// <summary>
/// A marked session a sink still lacks after it was offered from its kept file, with the marker that named the file;
/// the marker is null only where it could not be read.
/// </summary>
public sealed record DelayedTradeDeliveryEntry(
    DateOnly SessionDate,
    IReadOnlyList<DelayedTradeSinkFailure> Failures,
    DelayedTradeImportPartition Partition = null,
    DelayedTradeDeliveryLoss Loss = DelayedTradeDeliveryLoss.None
);

/// <summary>
/// A companion file a read went without: <see cref="Failure"/> says why it could not be read, and is null for a file
/// still holding another session, which is waited for rather than reported.
/// </summary>
public sealed record DelayedTradeUnreadFile(string SourceUrl, Exception Failure);
