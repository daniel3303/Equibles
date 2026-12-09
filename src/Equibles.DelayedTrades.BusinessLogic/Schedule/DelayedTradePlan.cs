namespace Equibles.DelayedTrades.BusinessLogic.Schedule;

// Rederive: the settle derives the session again even where it is marked (DelayedTradeSchedule.Plan says when).
public readonly record struct DelayedTradePlan(
    bool Intraday,
    bool Settle,
    bool Recheck,
    bool Rederive
)
{
    public bool IsEmpty => !Intraday && !Settle && !Recheck;
}
