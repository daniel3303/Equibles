namespace Equibles.Worker.Steps;

/// <summary>One turn of a step: where it resumes, and how it saves how far it got.</summary>
public sealed class WorkerStepRun
{
    private readonly Func<string, Task> _savePlace;

    public WorkerStepRun(string place, DateTime roundStartedAt, Func<string, Task> savePlace)
    {
        Place = place;
        RoundStartedAt = roundStartedAt;
        _savePlace = savePlace;
    }

    /// <summary>The place last saved; null to start from the top.</summary>
    public string Place { get; private set; }

    /// <summary>Tells a place saved in this round from one an earlier round left.</summary>
    public DateTime RoundStartedAt { get; }

    /// <summary>
    /// Saves the place. Call it only once the work before it is stored, so a stop repeats at most
    /// the piece in flight. A place outlives the round until the step saves null.
    /// </summary>
    public async Task SavePlace(string place)
    {
        await _savePlace(place);
        Place = place;
    }

    /// <summary>A run from the top whose place is kept nowhere, for a caller outside a worker.</summary>
    public static WorkerStepRun Unrecorded() =>
        new(place: null, DateTime.UtcNow, _ => Task.CompletedTask);
}
