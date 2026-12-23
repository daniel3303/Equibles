namespace Equibles.Worker.Steps;

/// <summary>
/// One named part of a worker's cycle. The name keys the step's stored progress, so renaming a
/// step forgets it.
/// </summary>
public sealed class WorkerStep
{
    public WorkerStep(
        string name,
        Func<WorkerStepRun, CancellationToken, Task<WorkerStepOutcome>> run
    )
    {
        Name = name;
        Run = run;
    }

    public WorkerStep(string name, Func<CancellationToken, Task> run)
        : this(
            name,
            async (_, cancellationToken) =>
            {
                await run(cancellationToken);
                return WorkerStepOutcome.Finished;
            }
        ) { }

    public string Name { get; }

    /// <summary>
    /// Runs one turn. A failure must escape as an exception: a swallowed one is recorded as
    /// finished work.
    /// </summary>
    public Func<WorkerStepRun, CancellationToken, Task<WorkerStepOutcome>> Run { get; }

    /// <summary>
    /// Steps declared earlier that go first. One that gave up for the round no longer holds this
    /// step back.
    /// </summary>
    public IReadOnlyList<string> After { get; init; } = [];

    /// <summary>
    /// Steps declared earlier whose work this step must not run without. One that gave up for the
    /// round takes this step out of the round with it.
    /// </summary>
    public IReadOnlyList<string> Requires { get; init; } = [];

    /// <summary>
    /// The version of what the step reads, at most 200 characters. A change makes a finished step
    /// outstanding again and drops a place saved under the older version. Null when nothing
    /// reopens the step within a round.
    /// </summary>
    public Func<WorkerStepInput, CancellationToken, Task<string>> InputVersion { get; init; }

    /// <summary>
    /// How often the step repeats while a longer step keeps the round open. Null for once a round.
    /// </summary>
    public TimeSpan? RepeatEvery { get; init; }
}
