namespace Equibles.DelayedTrades.BusinessLogic.SkippedSessions;

public enum SessionGapOutcome
{
    // The session holds a settled marker, so there is no gap.
    Settled,

    // Reported and acknowledged by this call.
    Acknowledged,

    // Acknowledged before: nothing is reported again.
    AlreadyAcknowledged,
}
