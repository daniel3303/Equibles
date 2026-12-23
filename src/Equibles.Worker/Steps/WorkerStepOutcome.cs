namespace Equibles.Worker.Steps;

public enum WorkerStepOutcome
{
    /// <summary>The step ran to its end for this round.</summary>
    Finished,

    /// <summary>
    /// The step did a bounded part of its work and has more. It must have made progress, since it
    /// gets its next turn as soon as no other step has waited longer.
    /// </summary>
    More,
}
