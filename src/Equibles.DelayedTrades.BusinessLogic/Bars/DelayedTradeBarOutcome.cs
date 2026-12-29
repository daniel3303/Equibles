namespace Equibles.DelayedTrades.BusinessLogic.Bars;

public enum DelayedTradeBarOutcome
{
    Inserted,
    OverwroteFeedBar,
    Rederived,
    Unchanged,
    SkippedBasis,
    SkippedInvalid,
    SkippedIdentity,
    Unsettled,

    // A healthy daily price feed bar the venue's prints or session results leave as it is.
    KeptFeedBar,
}
