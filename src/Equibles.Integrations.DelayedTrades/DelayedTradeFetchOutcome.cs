namespace Equibles.Integrations.DelayedTrades;

public enum DelayedTradeFetchOutcome
{
    Served = 0,

    // The venue answered that no file exists for the window (before the first print of a session, or a holiday).
    NoSession = 1,

    // A file that could not be read. A part of a session published as many parts that failed while the parts after it
    // read: a failed attempt, counted until the part is given up on for the intraday read. A companion file whose fetch
    // or parse failed, or that the venue answered missing after serving it for the same session: the session is read
    // without it and settled again once it reads.
    Unreadable = 2,
}
