namespace Equibles.Worker.Steps;

/// <summary>One attempt at a step: where it resumes, and how it saves how far it got.</summary>
public sealed class WorkerStepRun
{
    private readonly Func<string, Task> _savePlace;

    public WorkerStepRun(string place, Guid roundId, Func<string, Task> savePlace)
    {
        Place = place;
        RoundId = roundId;
        _savePlace = savePlace;
    }

    /// <summary>The place last saved; null to start from the top.</summary>
    public string Place { get; private set; }

    /// <summary>Tells a place saved in this round from one an earlier round left.</summary>
    public Guid RoundId { get; }

    /// <summary>
    /// Saves the place. Call it only once the work before it is stored, so a stop repeats at most
    /// the piece in flight. It throws when the place could not be stored; let that escape.
    /// </summary>
    public async Task SavePlace(string place)
    {
        await _savePlace(place);
        Place = place;
    }

    /// <summary>A run from the top whose place is kept nowhere, for a caller outside a worker.</summary>
    public static WorkerStepRun Unrecorded() =>
        new(place: null, Guid.NewGuid(), _ => Task.CompletedTask);
}
