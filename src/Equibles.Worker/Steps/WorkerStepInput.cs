namespace Equibles.Worker.Steps;

/// <summary>What a step's <see cref="WorkerStep.InputVersion"/> may read of its worker's round.</summary>
public sealed class WorkerStepInput
{
    private readonly Func<string, bool> _hasFinished;

    internal WorkerStepInput(string recordedVersion, Func<string, bool> hasFinished)
    {
        RecordedVersion = recordedVersion;
        _hasFinished = hasFinished;
    }

    /// <summary>
    /// The version the step last worked on. Returning it says that nothing changed, which is the
    /// answer while the inputs are still being written.
    /// </summary>
    public string RecordedVersion { get; }

    /// <summary>Whether the named step has run to its end in the current round.</summary>
    public bool HasFinished(string step) => _hasFinished(step);
}
