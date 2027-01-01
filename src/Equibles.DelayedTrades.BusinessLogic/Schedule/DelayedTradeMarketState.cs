namespace Equibles.DelayedTrades.BusinessLogic.Schedule;

// What one process remembers about a market between control ticks; a restart seeds owed sessions,
// fallback-sourced coverage and closing-poll completion once from the database and closing-session store.
public sealed class DelayedTradeMarketState
{
    public DateTime? LastIntradayPollUtc { get; set; }
    public DateTime? LastSettleAttemptUtc { get; set; }
    public DateOnly? SettledThroughDate { get; set; }
    public DateOnly? LastRecheckDate { get; set; }

    // Local weekday whose closing polls are over: the final refresh kept a whole file or brought nothing newer often
    // enough, nothing traded that day, or the day's last chance passed.
    public DateOnly? ClosingPollResolvedDate { get; set; }

    // How many final refreshes of a day brought nothing newer than the whole file already kept.
    public (DateOnly Day, int Count) FruitlessRefreshes { get; set; }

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

    // Sessions already alerted in this process as lost while the venue's previous-session file is stale. A session the
    // file has moved past, or one that expired, is acknowledged in the database instead (DelayedTradeDataset.SessionGap).
    public HashSet<DateOnly> ReportedLostSessions { get; } = [];

    // Expired sessions whose acknowledgement failed, tried again on every pass until it is stored; a restart finds them
    // again in the owed-session records and the kept files (DelayedTradeDataset.OwedSession).
    public HashSet<DateOnly> UnacknowledgedExpiredSessions { get; } = [];

    // A gap's acknowledgement, provisional fill or removal failed; it is retried every SettlePollMinutes from the
    // database alone.
    public bool GapWorkPending { get; set; }

    // A settled session's kept file is still owed to a session sink; it is offered again every SettlePollMinutes.
    public bool DeliveriesPending { get; set; }
    public DateTime? LastDeliveryAttemptUtc { get; set; }
}
