namespace Equibles.Worker.Steps;

/// <summary>How one call of <see cref="WorkerStepLedger.Run"/> ended.</summary>
public enum WorkerStepRoundEnd
{
    /// <summary>The round closed and every step of it finished.</summary>
    Complete,

    /// <summary>The round closed without a step that gave up, or without one that reads it.</summary>
    Incomplete,

    /// <summary>Another process took the round over; this one stopped working on it.</summary>
    TakenOver,
}
