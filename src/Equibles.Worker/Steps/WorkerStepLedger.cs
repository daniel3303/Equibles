using System.Diagnostics;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Worker.Steps;

/// <summary>
/// Runs a worker's cycle as a round of named steps and stores what each one finished, so a
/// restart continues the round instead of starting the list again. Without that, a cycle longer
/// than the time between two restarts never reaches its last steps.
/// </summary>
/// <remarks>
/// <para>
/// A round is closed once every step finished, or gave up after <see cref="AttemptsPerRound"/>
/// failures. The next turn goes to the step that has waited longest since it last had one, among
/// those whose earlier steps are settled; a step stopped mid-turn therefore goes behind the steps
/// it was holding up.
/// </para>
/// <para>
/// Progress lives in <see cref="BackfillState"/>: one row per step and one for the round. One
/// process at a time may run a worker's steps.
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

    private const int MaxNameLength = 100;

    private readonly string _worker;
    private readonly IReadOnlyList<WorkerStep> _steps;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;

    private Dictionary<string, BackfillState> _rows;
    private DateTime _roundStartedAt;
    private readonly Dictionary<string, Exception> _gaveUp = new(StringComparer.Ordinal);

    public WorkerStepLedger(
        string worker,
        IReadOnlyList<WorkerStep> steps,
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        TimeProvider timeProvider = null
    )
    {
        _worker = worker;
        _steps = steps;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        Validate();
    }

    // Naming only earlier steps keeps the prerequisites free of cycles, which would leave a round
    // open with nothing to run.
    private void Validate()
    {
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in _steps)
        {
            if (string.IsNullOrWhiteSpace(step.Name) || RowName(step.Name).Length > MaxNameLength)
                throw new ArgumentException($"Step name '{step.Name}' cannot key a stored row.");
            foreach (var earlier in step.After.Concat(step.Requires))
                if (!declared.Contains(earlier))
                    throw new ArgumentException(
                        $"Step '{step.Name}' follows '{earlier}', which is not declared before it."
                    );
            if (!declared.Add(step.Name))
                throw new ArgumentException($"Step '{step.Name}' is declared twice.");
        }
    }

    /// <summary>
    /// Runs every step that is due, in turns, until none is left or the rest wait out a failure.
    /// </summary>
    public async Task<WorkerStepRound> Run(CancellationToken cancellationToken)
    {
        await Load(cancellationToken);
        var resumed = RoundIsOpen;
        if (resumed)
        {
            _roundStartedAt = Row(_worker).StartedAt.Value;
            _logger.LogInformation(
                "{Worker} resumes its round of {RoundStartedAt:u}: {Finished} of {Steps} steps are finished",
                _worker,
                _roundStartedAt,
                _steps.Count(HasFinished),
                _steps.Count
            );
        }
        else
        {
            await OpenRound(cancellationToken);
        }

        var ran = new HashSet<string>(StringComparer.Ordinal);
        var reopened = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ReopenChanged(reopened, cancellationToken);
            var next = NextStep();
            if (next == null)
                break;
            ran.Add(next.Name);
            await RunTurn(next, cancellationToken);
        }

        if (_steps.All(IsSettled))
        {
            var closedAt = NotBeforeRound(Now());
            await Write(_worker, row => row.FinishedAt = closedAt);
            var unfinished = _steps
                .Where(step => !HasFinished(step))
                .Select(step => step.Name)
                .ToList();
            if (unfinished.Count > 0)
                _logger.LogWarning(
                    "{Worker} closed its round of {RoundStartedAt:u} without {Steps}",
                    _worker,
                    _roundStartedAt,
                    string.Join(", ", unfinished)
                );
            return new WorkerStepRound(resumed, ran, _gaveUp, RetryAt: null);
        }

        // Only a step that is backing off, or one behind it, is left.
        var retryAt = _steps
            .Where(step => !IsSettled(step))
            .Select(step => Row(step).RetryAt)
            .Where(at => at != null)
            .Min();
        return new WorkerStepRound(resumed, ran, _gaveUp, retryAt);
    }

    private bool RoundIsOpen =>
        Row(_worker) is { StartedAt: { } startedAt } round
        && (round.FinishedAt is not { } finishedAt || finishedAt < startedAt);

    // The round starts after every recorded finish, or a clock that moved back would count an
    // earlier round's work as this one's.
    private async Task OpenRound(CancellationToken cancellationToken)
    {
        var startedAt = Now();
        foreach (var finishedAt in _rows.Values.Select(row => row.FinishedAt).OfType<DateTime>())
            if (finishedAt >= startedAt)
                startedAt = finishedAt.AddMicroseconds(1);
        // Failures go first: a round opened over them would start with steps already given up.
        foreach (var step in _steps.Where(step => Row(step).Failures != null))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Write(
                RowName(step.Name),
                row =>
                {
                    row.Failures = null;
                    row.RetryAt = null;
                }
            );
        }
        _roundStartedAt = startedAt;
        await Write(_worker, row => row.StartedAt = startedAt);
    }

    private bool HasFinished(WorkerStep step) => Row(step).FinishedAt >= _roundStartedAt;

    private bool HasGivenUp(WorkerStep step) => Row(step).Failures >= AttemptsPerRound;

    // Finished, given up, or left out of the round because a step it requires gave up.
    private bool IsSettled(WorkerStep step) =>
        HasFinished(step) || HasGivenUp(step) || IsLeftOut(step);

    private bool IsLeftOut(WorkerStep step) =>
        step.Requires.Select(Step).Any(required => !HasFinished(required) && IsSettled(required));

    private WorkerStep NextStep()
    {
        var now = Now();
        return _steps
            .Where(step => IsDue(step, now))
            .Where(step => step.After.Concat(step.Requires).All(name => IsSettled(Step(name))))
            // Stable, so steps that never had a turn run in the declared order.
            .OrderBy(step => LastTurn(step))
            .FirstOrDefault();
    }

    private bool IsDue(WorkerStep step, DateTime now)
    {
        if (Row(step).RetryAt > now || IsLeftOut(step))
            return false;
        return !IsSettled(step) || (step.RepeatEvery is { } every && LastTurn(step) + every <= now);
    }

    private DateTime LastTurn(WorkerStep step)
    {
        var row = Row(step);
        var startedAt = row.StartedAt ?? DateTime.MinValue;
        var finishedAt = row.FinishedAt ?? DateTime.MinValue;
        return startedAt > finishedAt ? startedAt : finishedAt;
    }

    // Once per step and call: an input that changes all the time would otherwise keep the round
    // open for ever. A later change waits for the next round.
    private async Task ReopenChanged(HashSet<string> reopened, CancellationToken cancellationToken)
    {
        foreach (var step in _steps)
        {
            if (
                step.InputVersion == null
                || !HasFinished(step)
                || Row(step).RetryAt > Now()
                || reopened.Contains(step.Name)
            )
                continue;
            string version;
            try
            {
                version = await ReadInputVersion(step, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    exception,
                    "{Worker} could not tell whether the inputs of step {Step} changed; it stays finished",
                    _worker,
                    step.Name
                );
                reopened.Add(step.Name);
                continue;
            }
            if (version == Row(step).InputVersion)
                continue;
            reopened.Add(step.Name);
            await Write(RowName(step.Name), row => row.FinishedAt = null);
            _logger.LogInformation(
                "{Worker} runs step {Step} again: its inputs changed",
                _worker,
                step.Name
            );
        }
    }

    private Task<string> ReadInputVersion(WorkerStep step, CancellationToken cancellationToken) =>
        step.InputVersion(
            new WorkerStepInput(Row(step).InputVersion, name => HasFinished(Step(name))),
            cancellationToken
        );

    private async Task RunTurn(WorkerStep step, CancellationToken cancellationToken)
    {
        var name = RowName(step.Name);
        var watch = Stopwatch.StartNew();
        try
        {
            // Read before the work, so a change made while the step runs reopens it.
            var version =
                step.InputVersion == null
                    ? Row(step).InputVersion
                    : await ReadInputVersion(step, cancellationToken);
            var startedAt = Now();
            await Write(
                name,
                row =>
                {
                    if (row.InputVersion != version)
                    {
                        row.InputVersion = version;
                        row.Place = null;
                        row.FinishedAt = null;
                    }
                    row.StartedAt = startedAt;
                }
            );
            var run = new WorkerStepRun(
                Row(step).Place,
                _roundStartedAt,
                place => Write(name, row => row.Place = place)
            );
            var outcome = await step.Run(run, cancellationToken);
            var endedAt = NotBeforeRound(Now());
            await Write(
                name,
                row =>
                {
                    row.Failures = null;
                    row.RetryAt = null;
                    if (outcome == WorkerStepOutcome.Finished)
                        row.FinishedAt = endedAt;
                    else
                        row.StartedAt = endedAt;
                }
            );
            _logger.LogInformation(
                "{Worker} step {Step} {Outcome} after {Elapsed}",
                _worker,
                step.Name,
                outcome,
                watch.Elapsed
            );
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            await RecordFailure(step, exception);
        }
    }

    private async Task RecordFailure(WorkerStep step, Exception exception)
    {
        var failures = (Row(step).Failures ?? 0) + 1;
        var delay = RetryDelays[Math.Min(failures, RetryDelays.Length) - 1];
        var failedAt = Now();
        await Write(
            RowName(step.Name),
            row =>
            {
                row.Failures = failures;
                row.StartedAt = failedAt;
                row.RetryAt = failedAt + delay;
            }
        );
        if (HasGivenUp(step))
        {
            _gaveUp[step.Name] = exception;
            _logger.LogError(
                exception,
                "{Worker} step {Step} failed {Failures} times and waits for the next round",
                _worker,
                step.Name,
                failures
            );
        }
        else
        {
            _logger.LogWarning(
                exception,
                "{Worker} step {Step} failed; it keeps its place and is tried again in {Delay}",
                _worker,
                step.Name,
                delay
            );
        }
    }

    private WorkerStep Step(string name) => _steps.First(step => step.Name == name);

    private string RowName(string step) => $"{_worker}/{step}";

    private BackfillState Row(WorkerStep step) => Row(RowName(step.Name));

    private BackfillState Row(string name)
    {
        if (!_rows.TryGetValue(name, out var row))
            _rows[name] = row = new BackfillState { Name = name };
        return row;
    }

    private DateTime NotBeforeRound(DateTime at) => at < _roundStartedAt ? _roundStartedAt : at;

    // Whole microseconds, as Postgres stores them: a finer time would compare differently once
    // read back.
    private DateTime Now()
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private async Task Load(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var states = scope.ServiceProvider.GetService<BackfillStateRepository>();
        if (states == null)
        {
            _logger.LogWarning(
                "{Worker} runs without a stored step ledger: no BackfillStateRepository is registered",
                _worker
            );
            _rows ??= new Dictionary<string, BackfillState>(StringComparer.Ordinal);
            return;
        }
        _rows = await states
            .GetByWorker(_worker)
            .AsNoTracking()
            .ToDictionaryAsync(row => row.Name, StringComparer.Ordinal, cancellationToken);
    }

    // Not cancellable: the work it records is already stored, and one small row is quicker to
    // write than that work is to repeat.
    private async Task Write(string name, Action<BackfillState> change)
    {
        var row = Row(name);
        change(row);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var states = scope.ServiceProvider.GetService<BackfillStateRepository>();
        if (states == null)
            return;
        var stored = await states.GetByName(name) ?? states.Add(new BackfillState { Name = name });
        change(stored);
        await states.SaveChanges();
    }
}
