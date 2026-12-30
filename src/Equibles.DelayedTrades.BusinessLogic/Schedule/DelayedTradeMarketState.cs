namespace Equibles.DelayedTrades.BusinessLogic.Schedule;

// What one process remembers about a market between control ticks; a restart seeds owed sessions,
// fallback-sourced coverage and closing-poll completion once from the database and closing-session store.
public sealed class DelayedTradeMarketState
{
    public DateTime? LastIntradayPollUtc { get; set; }
    public DateTime? LastSettleAttemptUtc { get; set; }
    public DateOnly? SettledThroughDate { get; set; }
    public DateOnly? LastRecheckDate { get; set; }

    // Local weekday on which the post-completion closing poll is already satisfied (whole snapshot kept,
    // NoSession returned, or CURRENT_TRADING_DAY served another session).
    public DateOnly? ClosingPollResolvedDate { get; set; }

    // Sessions seen intraday in the lookback window that do not yet have a SettledBars marker.
    public HashSet<DateOnly> OwedSessions { get; } = [];

    // Subset of OwedSessions that have a kept closing file on disk and can retry from disk if refused.
    public HashSet<DateOnly> KeptOwedSessions { get; } = [];

    // Date of the newest SettledBars marker when it was written from CURRENT_TRADING_DAY rather than
    // PREVIOUS_TRADING_DAY, so one extra authoritative check runs after the next weekday's closing poll.
    public DateOnly? NewestMarkerFallbackDate { get; set; }

    // Local weekday on which that extra post-closing authoritative check already ran without throwing.
    public DateOnly? LastLateAuthoritativeCheckDate { get; set; }

    // Staleness notice recomputed on settle passes and carried across intraday-only passes so
    // DelayedTradesLastError is never wiped while authoritative coverage lags or an owed session is missing.
    public string StaleNotice { get; set; }

    public bool IsSeeded { get; set; }

    // Sessions already alerted in this process as unretained/lost or expired, keeping alerts transition-only.
    public HashSet<DateOnly> ReportedLostSessions { get; } = [];
    public HashSet<DateOnly> ReportedExpiredSessions { get; } = [];
}
