namespace Equibles.DelayedTrades.BusinessLogic;

public static class DelayedTradeDataset
{
    // The settled-session marker family; bump the suffix when the derivation rules change and every session must re-derive.
    public const string SettledBars = "delayed-trades-eod-v1";

    // One marker per market and session date the venue's session-results table was compared with the store, a date
    // with no session included; bump the suffix to compare every session in the horizon again. A no-session marker is
    // the one with IsinCount zero: a session marker always counts its table's rows, and the parser refuses an empty
    // table. The closed-date sweep reads it to remove placeholder bars the feed puts back, without asking again.
    public const string SessionResultsRepair = "session-results-repair-v1";

    // One acknowledgement per market and session no file will settle any more: the venue's previous-session file rolled
    // past it and no closing file was kept, or it expired unsettled. It is written in the save that reports the gap, so a
    // restart reports it once, and is removed when the session settles whole. It is never a settled marker: the session
    // stays owed, and its minutes stay missing. BarsInserted counts the daily bars filled provisionally from the
    // session's last readings (SkippedSessionService) and BarsUnsettled the fills still to retry.
    public const string SessionGap = "delayed-trades-session-gap-v1";

    // One owner per daily bar SkippedSessionService inserted, saved with it (ProvisionalBarRecord); the scope key is
    // MARKET:PRICE-ID. MatchedCount one says the last settled file of the session prices the bar; with zero no file does,
    // and the session's gap stands. The record outlives the settlement, as a later file can still cancel every trade.
    public const string ProvisionalBar = "delayed-trades-provisional-bar-v1";

    public static string ProvisionalBarScope(string marketCode, Guid priceId) =>
        $"{marketCode}:{priceId:N}";

    // One row per market and session seen trading and not settled yet, kept until the session settles or its gap is
    // acknowledged, so a session that expires between two processes is still reported.
    public const string OwedSession = "delayed-trades-owed-session-v1";

    // One marker per market and ISIN of a line its register records as terminated, written once the line is stored
    // withdrawn with its history (MatchedCount one) or refused for good (MatchedCount zero); the scope key is
    // MARKET:ISIN and the date the line's last session, or the register's termination date for a refused line. Bump the
    // suffix to read every retired line again.
    public const string RetiredLineHistory = "retired-line-history-v1";

    public static string RetiredLineScope(string marketCode, string isin) => $"{marketCode}:{isin}";

    public static bool IsNoSessionMarker(int isinCount) => isinCount == 0;
}
