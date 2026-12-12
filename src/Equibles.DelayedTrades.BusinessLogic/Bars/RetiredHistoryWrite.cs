namespace Equibles.DelayedTrades.BusinessLogic.Bars;

// What writing one retired line's history did. IdentityRefused: the listing is no longer the withdrawn, verified line
// of that ISIN it was matched to. FeedSeries: its series holds daily price feed bars, so nothing was written.
public sealed record RetiredHistoryWrite(
    int Inserted,
    int Rederived,
    int Unchanged,
    int SkippedInvalid,
    int AdjustmentEvents,
    bool IdentityRefused,
    bool FeedSeries
)
{
    public static readonly RetiredHistoryWrite Refused = new(0, 0, 0, 0, 0, true, false);

    public bool Written => !IdentityRefused && !FeedSeries;
}
