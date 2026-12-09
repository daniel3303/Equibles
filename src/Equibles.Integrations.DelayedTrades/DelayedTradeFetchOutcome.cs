namespace Equibles.Integrations.DelayedTrades;

public enum DelayedTradeFetchOutcome
{
    Served = 0,

    // The venue answered that no file exists for the window (before the first print of a session, or a holiday).
    NoSession = 1,

    // A part of a session published as many parts that could not be read while the parts after it could: a
    // failed attempt, counted until the part is given up on for the intraday read.
    Unreadable = 2,
}
