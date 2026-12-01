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
}
