namespace Equibles.Worker.Steps;

/// <summary>What one call of <see cref="WorkerStepLedger.Run"/> did.</summary>
/// <param name="End">How it ended.</param>
/// <param name="Resumed">Whether it continued a round an earlier process or cycle left open.</param>
/// <param name="Ran">The steps this call ran, finished or not.</param>
public sealed record WorkerStepRound(
    WorkerStepRoundEnd End,
    bool Resumed,
    IReadOnlySet<string> Ran
);
