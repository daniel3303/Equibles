namespace Equibles.DelayedTrades.BusinessLogic.Schedule;

// Rederive: the settle derives the session again even where it is marked (DelayedTradeSchedule.Plan says when).
// LateAuthoritativeCheck: one extra previous-session check after the closing poll while the newest marker is
// fallback-sourced, catching late venue flips without re-deriving an already authoritative older session.
// RetryKeptFallback: retries a refused fallback settlement from disk, or a session gap's failed work from the database,
// without fetching the venue.
// RetryDeliveries: offers the session sinks again, from disk, the settled sessions they still lack.
public readonly record struct DelayedTradePlan(
    bool Intraday,
    bool Settle,
    bool Recheck,
    bool Rederive,
    bool LateAuthoritativeCheck = false,
    bool RetryKeptFallback = false,
    bool RetryDeliveries = false
)
{
    public bool IsEmpty =>
        !Intraday
        && !Settle
        && !Recheck
        && !LateAuthoritativeCheck
        && !RetryKeptFallback
        && !RetryDeliveries;
}
