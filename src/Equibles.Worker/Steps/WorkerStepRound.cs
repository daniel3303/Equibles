namespace Equibles.Worker.Steps;

/// <summary>What one call of <see cref="WorkerStepLedger.Run"/> did.</summary>
/// <param name="Resumed">Whether it continued a round an earlier process or cycle left open.</param>
/// <param name="Ran">The steps that had a turn, finished or not.</param>
/// <param name="GaveUp">The steps that failed their last attempt of the round, with the failure.</param>
/// <param name="RetryAt">When a failed step may be tried again; null once the round is closed.</param>
public sealed record WorkerStepRound(
    bool Resumed,
    IReadOnlySet<string> Ran,
    IReadOnlyDictionary<string, Exception> GaveUp,
    DateTime? RetryAt
);
