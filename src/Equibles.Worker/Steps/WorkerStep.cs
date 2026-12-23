namespace Equibles.Worker.Steps;

/// <summary>
/// One named part of a worker's cycle. The name keys the step's stored progress, so renaming a
/// step forgets it.
/// </summary>
public sealed class WorkerStep
{
    public WorkerStep(string name, Func<WorkerStepRun, CancellationToken, Task> run)
    {
        Name = name;
        Run = run;
    }

    public WorkerStep(string name, Func<CancellationToken, Task> run)
        : this(name, (_, cancellationToken) => run(cancellationToken)) { }

    public string Name { get; }

    /// <summary>
    /// Runs the step to its end. A failure must escape as an exception: a swallowed one is recorded
    /// as finished work.
    /// </summary>
    public Func<WorkerStepRun, CancellationToken, Task> Run { get; }

    /// <summary>
    /// Earlier steps whose finished output this step reads. It runs only once each has finished in
    /// the same round; one that did not takes this step out of the round with it. Steps that only follow another need nothing here: the declared
    /// order holds for all of them.
    /// </summary>
    public IReadOnlyList<string> Requires { get; init; } = [];

    /// <summary>
    /// Keeps the saved place when the step finishes and when a new round opens, for a step that
    /// covers its rows over several rounds.
    /// </summary>
    public bool PlaceOutlivesRound { get; init; }
}
