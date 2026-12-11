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

    public static bool IsNoSessionMarker(int isinCount) => isinCount == 0;
}
