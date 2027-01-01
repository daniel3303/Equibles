using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.EquityMarkets.Data.Catalog;

namespace Equibles.DelayedTrades.BusinessLogic.Schedule;

// Pure: decides from the market's local clock which fetches are due. There is no venue calendar, so a holiday is
// simply a settle attempt that finds an already-marked file, and the file's own prints name the session date.
public static class DelayedTradeSchedule
{
    // A day that traded and still lacks a whole closing file is asked once more from here, whatever the cadence.
    private static readonly TimeOnly LastClosingPoll = new(23, 45);

    public static DelayedTradePlan Plan(
        EquityMarket market,
        TimeZoneInfo zone,
        DateTime utcNow,
        DelayedTradeScraperOptions options,
        DelayedTradeMarketState state,
        bool readsParts = false
    )
    {
        var local = DelayedTradeClock.Local(utcNow, zone);
        var time = TimeOnly.FromDateTime(local);
        var date = DateOnly.FromDateTime(local);
        var weekday = IsWeekday(local.DayOfWeek);

        // A venue publishing parts is read from well before the open, a few parts a poll, and is never rechecked:
        // its previous session's parts never change, and a re-read would cost a whole session of requests.
        var intradayStart = market.SessionOpen.AddMinutes(
            -(readsParts ? options.PartLeadMinutes : options.PreOpenMinutes)
        );
        var intradayEnd = market.ClosingAuctionEnd.AddMinutes(options.PostAuctionMinutes);
        var intraday =
            weekday
            && (
                (time >= intradayStart && time <= intradayEnd)
                || ClosingPollDue(market, zone, state, local, intradayEnd, options, readsParts)
            )
            && IsDue(
                state.LastIntradayPollUtc,
                utcNow,
                readsParts ? options.PartPollMinutes : options.IntradayPollMinutes
            );
        var lastClosingPollDue =
            !readsParts
            && weekday
            && time >= LastClosingPoll
            && state.ClosingPollResolvedDate != date
            && !HasPolledSince(state, zone, date, LastClosingPoll);

        var target = SettleTarget(local, options);
        var regularSettle =
            (state.SettledThroughDate == null || state.SettledThroughDate < target)
            && IsDue(state.LastSettleAttemptUtc, utcNow, options.SettlePollMinutes);

        var fallbackDeadlineDue = !readsParts && FallbackDeadlineDue(market, zone, local, state);

        var retriableKeptFallbackDue =
            !readsParts
            && (
                state.GapWorkPending
                || state.KeptOwedSessions.Any(day => FallbackDue(day, null, local, market))
            )
            && IsDue(state.LastSettleAttemptUtc, utcNow, options.SettlePollMinutes);

        var recheckTime = market.SessionOpen.AddMinutes(options.RecheckMinutesAfterOpen);
        var recheck =
            !readsParts
            && options.RecheckMinutesAfterOpen > 0
            && weekday
            && time >= recheckTime
            && state.LastRecheckDate != date
            && (
                state.LastSettleAttemptUtc == null
                || DelayedTradeClock.Local(state.LastSettleAttemptUtc.Value, zone)
                    < date.ToDateTime(recheckTime)
                || IsDue(state.LastSettleAttemptUtc, utcNow, options.SettlePollMinutes)
            );

        // While the newest marker is current-session-sourced, run one extra authoritative check after the next
        // weekday's closing poll has completed so late venue flips past the midday recheck are promoted without
        // polling over the weekend or running ahead of the closing poll. A final refresh that was tried is enough: the
        // current-session file may stay unreadable all evening.
        var completionTime = CompletionTime(market, options);
        var lateAuthoritativeCheck =
            !readsParts
            && state.NewestMarkerFallbackDate != null
            && date > state.NewestMarkerFallbackDate
            && weekday
            && time > completionTime
            && (
                state.ClosingPollResolvedDate == date
                || HasPolledSince(state, zone, date, FinalRefreshTime(market, options))
            )
            && state.LastLateAuthoritativeCheckDate != date
            && (
                state.LastSettleAttemptUtc == null
                || DelayedTradeClock.Local(state.LastSettleAttemptUtc.Value, zone)
                    < date.ToDateTime(completionTime)
                || IsDue(state.LastSettleAttemptUtc, utcNow, options.SettlePollMinutes)
            );

        var settle = regularSettle || fallbackDeadlineDue || lateAuthoritativeCheck;
        var retryKeptFallback = retriableKeptFallbackDue && !settle && !recheck;
        var retryDeliveries =
            !readsParts
            && state.DeliveriesPending
            && IsDue(state.LastDeliveryAttemptUtc, utcNow, options.SettlePollMinutes);

        // A recheck due beside a settle (the first tick after a restart, past the recheck time) still re-derives: the
        // day's recheck is spent on that settle, and a session marked before the restart would otherwise keep what an
        // older release derived from it, such as a session settled before the release that reads its funds file.
        return new DelayedTradePlan(
            intraday || lastClosingPollDue,
            settle,
            recheck,
            Rederive: recheck,
            LateAuthoritativeCheck: lateAuthoritativeCheck,
            RetryKeptFallback: retryKeptFallback,
            RetryDeliveries: retryDeliveries
        );
    }

    // Whether an owed session (seen intraday, not yet marked settled) is due for fallback settlement from its kept
    // closing file: immediately when the venue's previous-session file already skipped past it, or from the next
    // local calendar day's SessionOpen (Saturday for Friday).
    public static bool FallbackDue(
        DateOnly owedSession,
        DateOnly? servedSession,
        DateTime localNow,
        EquityMarket market
    ) =>
        (servedSession != null && servedSession > owedSession)
        || localNow >= owedSession.AddDays(1).ToDateTime(market.SessionOpen);

    // The last weekday whose file the venue is expected to have flipped to: yesterday's session from the settle
    // window start, the one before it until then. Weekends and holidays resolve to an already-settled date.
    public static DateOnly SettleTarget(DateTime local, DelayedTradeScraperOptions options)
    {
        var date = DateOnly.FromDateTime(local);
        var candidate =
            TimeOnly.FromDateTime(local) >= options.SettleWindowStart
                ? date.AddDays(-1)
                : date.AddDays(-2);
        while (!IsWeekday(candidate.DayOfWeek))
            candidate = candidate.AddDays(-1);
        return candidate;
    }

    // The local time from which the closing auction's own prints have aged past the enforced delay.
    public static TimeOnly CompletionTime(
        EquityMarket market,
        DelayedTradeScraperOptions options
    ) => market.ClosingAuctionEnd.AddMinutes(Math.Max(0, options.PublicationDelayMinutes) + 1);

    // The local time from which one poll takes what was published after the first closing file: the end of the intraday
    // window, or the completion time where that comes later.
    public static TimeOnly FinalRefreshTime(EquityMarket market, DelayedTradeScraperOptions options)
    {
        var windowEnd = market.ClosingAuctionEnd.AddMinutes(options.PostAuctionMinutes);
        var completion = CompletionTime(market, options);
        return windowEnd > completion ? windowEnd : completion;
    }

    // Whether the day's last chance for a closing file has come.
    public static bool IsLastClosingPoll(DateTime local) =>
        TimeOnly.FromDateTime(local) >= LastClosingPoll;

    // What a market counts as settled through after a settle attempt found or wrote a session. The target is
    // settled unless the intraday polls saw prints of it, in which case the venue has not flipped its file yet. A
    // session settled without one of its files (sessionWhole false) settles nothing yet: the settle stays due every
    // SettlePollMinutes, and the marker's unread count makes it derive the session again once the file reads.
    public static DateOnly? SettledThrough(
        DateOnly? current,
        DateOnly? sessionDate,
        DateOnly target,
        bool targetSeenIntraday,
        bool sessionWhole = true
    )
    {
        if (!sessionWhole)
            return current;
        var settled =
            sessionDate != null && sessionDate < target && targetSeenIntraday
                ? sessionDate.Value
                : Later(sessionDate, target);
        return Later(current, settled);
    }

    public static bool IsWeekday(DayOfWeek day) =>
        day != DayOfWeek.Saturday && day != DayOfWeek.Sunday;

    // For a file venue, a closing poll stays owed on each local weekday past CompletionTime, even across a restart,
    // until the worker resolves the day (DelayedTradeMarketState.ClosingPollResolvedDate).
    // For a parts venue, keep the single post-window poll when the last in-window poll fell short of completion.
    private static bool ClosingPollDue(
        EquityMarket market,
        TimeZoneInfo zone,
        DelayedTradeMarketState state,
        DateTime local,
        TimeOnly intradayEnd,
        DelayedTradeScraperOptions options,
        bool readsParts
    )
    {
        var time = TimeOnly.FromDateTime(local);
        var date = DateOnly.FromDateTime(local);
        if (!readsParts)
            return time > CompletionTime(market, options) && state.ClosingPollResolvedDate != date;

        if (state.LastIntradayPollUtc == null || time <= intradayEnd)
            return false;
        var lastPoll = DelayedTradeClock.Local(state.LastIntradayPollUtc.Value, zone);
        return DateOnly.FromDateTime(lastPoll) == date
            && TimeOnly.FromDateTime(lastPoll) <= CompletionTime(market, options);
    }

    // Triggers a settle immediately when an owed session crosses its SessionOpen fallback deadline without waiting
    // out SettlePollMinutes from an earlier pre-deadline attempt.
    private static bool FallbackDeadlineDue(
        EquityMarket market,
        TimeZoneInfo zone,
        DateTime local,
        DelayedTradeMarketState state
    )
    {
        if (state.OwedSessions.Count == 0)
            return false;
        DateTime? lastAttemptLocal =
            state.LastSettleAttemptUtc == null
                ? null
                : DelayedTradeClock.Local(state.LastSettleAttemptUtc.Value, zone);
        foreach (var owed in state.OwedSessions)
        {
            var deadline = owed.AddDays(1).ToDateTime(market.SessionOpen);
            if (local >= deadline && (lastAttemptLocal == null || lastAttemptLocal < deadline))
                return true;
        }
        return false;
    }

    private static bool HasPolledSince(
        DelayedTradeMarketState state,
        TimeZoneInfo zone,
        DateOnly date,
        TimeOnly time
    ) =>
        state.LastIntradayPollUtc != null
        && DelayedTradeClock.Local(state.LastIntradayPollUtc.Value, zone) >= date.ToDateTime(time);

    private static DateOnly Later(DateOnly? left, DateOnly right) =>
        left == null || left < right ? right : left.Value;

    private static bool IsDue(DateTime? lastAttemptUtc, DateTime utcNow, int intervalMinutes) =>
        lastAttemptUtc == null
        || lastAttemptUtc <= utcNow - TimeSpan.FromMinutes(Math.Max(1, intervalMinutes));
}
