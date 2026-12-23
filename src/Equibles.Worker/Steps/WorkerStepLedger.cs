using System.Diagnostics;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Worker.Steps;

/// <summary>
/// Runs a worker's cycle as a round of named steps in their declared order and stores the finished
/// ones, so a restart continues after them instead of starting the list again. Without that, a cycle
/// longer than the time between two restarts never reaches its last steps.
/// </summary>
/// <remarks>
/// <para>
/// Every round runs every step once. A step that fails <see cref="AttemptsPerRound"/> times gives
/// up: the steps that read its output are left out, the others run, and the round closes as
/// incomplete. The next round starts from the first step again.
/// </para>
/// <para>
/// The next step is always the first declared one the round has neither finished nor given up. The
/// list can therefore change between two processes: a step a release adds or moves runs at its
/// declared place in the open round, and nothing finished runs again.
/// </para>
/// <para>
/// The round lives in the worker's <see cref="Sec.Data.Models.BackfillState"/> row. Every write
/// names the round and the token of the run that loaded it, so the process that loaded it last owns
/// it: an older one still running finds no row to write, and stops.
/// </para>
/// </remarks>
public sealed class WorkerStepLedger
{
    internal const int AttemptsPerRound = 3;

    internal static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
    ];

    // One small row: a statement that takes longer waits on a lock or on a database that is gone.
    private static readonly TimeSpan StatementTimeout = TimeSpan.FromSeconds(10);

    private const int MaxNameLength = 100;
    private const int MaxReasonLength = 500;

    private readonly string _worker;
    private readonly IReadOnlyList<WorkerStep> _steps;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;
    private readonly Func<string, Exception, Task> _reportGaveUp;
    private readonly TimeProvider _timeProvider;

    private readonly Guid _runToken = Guid.NewGuid();
    private readonly HashSet<string> _ran = new(StringComparer.Ordinal);
    private WorkerRoundState _state;
    private bool _resumed;
    private bool _takenOver;
    private CancellationTokenSource _ownership;

    public WorkerStepLedger(
        string worker,
        IReadOnlyList<WorkerStep> steps,
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        Func<string, Exception, Task> reportGaveUp = null,
        TimeProvider timeProvider = null
    )
    {
        _worker = worker;
        _steps = steps;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _reportGaveUp = reportGaveUp ?? ((_, _) => Task.CompletedTask);
        _timeProvider = timeProvider ?? TimeProvider.System;
        Validate();
    }

    private void Validate()
    {
        if (_steps.Count == 0)
            throw new ArgumentException($"Worker '{_worker}' declares no steps.");
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in _steps)
        {
            if (string.IsNullOrWhiteSpace(step.Name) || step.Name.Length > MaxNameLength)
                throw new ArgumentException($"Step name '{step.Name}' cannot be stored.");
            if (step.Requires.FirstOrDefault(name => !declared.Contains(name)) is { } undeclared)
                throw new ArgumentException(
                    $"Step '{step.Name}' requires '{undeclared}', which is not declared before it."
                );
            if (!declared.Add(step.Name))
                throw new ArgumentException($"Step '{step.Name}' is declared twice.");
        }
    }

    /// <summary>
    /// Runs the open round from its stored step, or a new one, to its end. A database failure of
    /// the ledger itself escapes and leaves the round open for the next call. Call it once.
    /// </summary>
    public async Task<WorkerStepRound> Run(CancellationToken stoppingToken)
    {
        // Cancelled as well when another process takes the round over, so the step in flight stops.
        using var ownership = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _ownership = ownership;
        try
        {
            await TakeRound(ownership.Token);
            while (_state.Step != null)
                await RunNext(ownership.Token);
        }
        catch (Exception) when (_takenOver && !stoppingToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "{Worker} stops its round: another process has taken it over",
                _worker
            );
            return new WorkerStepRound(WorkerStepRoundEnd.TakenOver, _resumed, _ran);
        }

        if (_state.Unfinished.IsEmpty)
            return new WorkerStepRound(WorkerStepRoundEnd.Complete, _resumed, _ran);
        _logger.LogWarning(
            "{Worker} closed its round of {RoundStartedAt:u} without {Steps}",
            _worker,
            _state.StartedAt,
            string.Join(", ", _state.Unfinished.Keys)
        );
        return new WorkerStepRound(WorkerStepRoundEnd.Incomplete, _resumed, _ran);
    }

    private async Task TakeRound(CancellationToken cancellationToken)
    {
        var stored = await Store(
            async (states, token) =>
            {
                await states.EnsureExists(_worker, token);
                return await states
                    .GetAll()
                    .AsNoTracking()
                    .SingleAsync(row => row.Name == _worker, token);
            },
            cancellationToken
        );
        var last = stored == null ? new WorkerRoundState() : WorkerRoundState.Read(stored);
        if (stored == null)
            _logger.LogWarning(
                "{Worker} runs without a stored step ledger: no BackfillStateRepository is registered",
                _worker
            );
        // The stored step only tells an open round from a closed one: a release may have declared
        // another step before it. An open round with nothing left to run gives way to a new one.
        var next = last.Step == null ? null : NextStep(last);
        _resumed = next != null;
        var taken = _resumed
            ? last.At(next.Name)
            : new WorkerRoundState
            {
                RoundId = Guid.NewGuid(),
                StartedAt = Now(),
                Step = _steps[0].Name,
                Places = last.Places.RemoveRange(
                    last.Places.Keys.Where(name =>
                        !_steps.Any(step => step.Name == name && step.PlaceOutlivesRound)
                    )
                ),
            };
        await Save(taken, stored?.RoundId, stored?.RunToken, cancellationToken);
        if (_resumed)
            _logger.LogInformation(
                "{Worker} resumes its round of {RoundStartedAt:u} at step {Step}",
                _worker,
                taken.StartedAt,
                taken.Step
            );
    }

    private WorkerStep NextStep(WorkerRoundState state) =>
        _steps.FirstOrDefault(step => !state.HasSettled(step.Name));

    private async Task RunNext(CancellationToken cancellationToken)
    {
        var step = _steps.First(candidate => candidate.Name == _state.Step);
        if (step.Requires.FirstOrDefault(name => !_state.Finished.Contains(name)) is { } missing)
        {
            _logger.LogWarning(
                "{Worker} leaves step {Step} out of this round: {Required} did not finish",
                _worker,
                step.Name,
                missing
            );
            await MoveOn(step, $"left out: {missing} did not finish", cancellationToken);
            return;
        }

        if (_state.RetryAt is { } retryAt)
        {
            var wait = retryAt - Now();
            // The bound holds against a clock that was ahead when the time was stored.
            if (wait > RetryDelays[^1])
                wait = RetryDelays[^1];
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, _timeProvider, cancellationToken);
            // Also proves, after the wait, that the round is still this process's.
            await Save(_state with { RetryAt = null }, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();

        _ran.Add(step.Name);
        var watch = Stopwatch.StartNew();
        var run = new WorkerStepRun(
            _state.Places.GetValueOrDefault(step.Name),
            _state.RoundId,
            place => Save(_state.WithPlace(step.Name, place), cancellationToken)
        );
        try
        {
            await step.Run(run, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            await RecordFailure(step, exception, cancellationToken);
            return;
        }
        await MoveOn(step, reason: null, cancellationToken);
        _logger.LogInformation(
            "{Worker} finished step {Step} after {Elapsed}",
            _worker,
            step.Name,
            watch.Elapsed
        );
    }

    // One write settles the step and names the next, or closes the round, so no stop falls between.
    private Task MoveOn(WorkerStep step, string reason, CancellationToken cancellationToken)
    {
        var state =
            reason == null
                ? _state with
                {
                    Finished = _state.Finished.Add(step.Name),
                }
                : _state with
                {
                    Unfinished = _state.Unfinished.SetItem(step.Name, reason),
                };
        if (!step.PlaceOutlivesRound)
            state = state.WithPlace(step.Name, null);
        var next = NextStep(state);
        return Save(
            state.At(next?.Name) with
            {
                FinishedAt = next == null ? Now() : null,
            },
            cancellationToken
        );
    }

    private async Task RecordFailure(
        WorkerStep step,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        var failures = _state.Failures + 1;
        if (failures < AttemptsPerRound)
        {
            var delay = RetryDelays[failures - 1];
            await Save(
                _state with
                {
                    Failures = failures,
                    RetryAt = Now() + delay,
                },
                cancellationToken
            );
            _logger.LogWarning(
                exception,
                "{Worker} step {Step} failed; it keeps its place and is tried again in {Delay}",
                _worker,
                step.Name,
                delay
            );
            return;
        }

        var reason = $"gave up: {exception.GetType().Name}: {exception.Message}";
        await MoveOn(
            step,
            reason.Length > MaxReasonLength ? reason[..MaxReasonLength] : reason,
            cancellationToken
        );
        _logger.LogError(
            exception,
            "{Worker} step {Step} failed {Failures} times and waits for the next round",
            _worker,
            step.Name,
            failures
        );
        await _reportGaveUp(step.Name, exception);
    }

    private DateTime Now() => _timeProvider.GetUtcNow().UtcDateTime;

    private Task Save(WorkerRoundState next, CancellationToken cancellationToken) =>
        Save(next, _state.RoundId, _runToken, cancellationToken);

    private async Task Save(
        WorkerRoundState next,
        Guid? loadedRoundId,
        Guid? loadedRunToken,
        CancellationToken cancellationToken
    )
    {
        var row = next.ToRow(_worker, _runToken);
        var owned = await Store<bool?>(
            async (states, token) =>
                await states.ReplaceRound(row, loadedRoundId, loadedRunToken, token),
            cancellationToken
        );
        if (owned == false)
        {
            _takenOver = true;
            await _ownership.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
        // Only here: a state the database refused must never decide what runs next.
        _state = next;
    }

    // Null when the host registers no store, which leaves the round in memory.
    private async Task<T> Store<T>(
        Func<BackfillStateRepository, CancellationToken, Task<T>> statement,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var states = scope.ServiceProvider.GetService<BackfillStateRepository>();
        if (states == null)
            return default;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StatementTimeout);
        try
        {
            return await statement(states, limit.Token);
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The step ledger of {_worker} did not answer within {StatementTimeout}.",
                exception
            );
        }
    }
}
