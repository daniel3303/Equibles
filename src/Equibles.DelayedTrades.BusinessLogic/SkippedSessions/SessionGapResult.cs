namespace Equibles.DelayedTrades.BusinessLogic.SkippedSessions;

// BarFailures are the provisional fills that threw; the gap keeps their count and the next call tries them again.
public sealed record SessionGapResult(
    SessionGapOutcome Outcome,
    IReadOnlyList<Exception> BarFailures
);
