using System.Globalization;
using Equibles.Core.Contracts;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Messaging.Contracts.Activity;
using Equibles.Worker.Steps;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Equibles.Worker;

public abstract class BaseScraperWorker : BackgroundService
{
    protected readonly ILogger Logger;
    protected readonly IServiceScopeFactory ScopeFactory;
    protected readonly ErrorReporter ErrorReporter;

    private bool _retrySoonRequested;
    private bool _continuationRequested;
    private bool _stepsUnfinished;
    private int _consecutiveFailures;
    private bool _errorReportedForStreak;
    private CancellationToken _hostStopping;

    protected abstract string WorkerName { get; }
    protected abstract TimeSpan SleepInterval { get; }
    protected abstract ErrorSource ErrorSource { get; }

    /// <summary>
    /// Resolves the bus lazily — direct <see cref="IBus.Publish{T}"/> calls
    /// don't go through the EF outbox, so activity events stay fire-and-forget
    /// (a dropped event is fine; a stuck transaction would be worse). Returns
    /// null if no bus is registered, so tests and any host that wires the
    /// worker without messaging still run.
    /// </summary>
    private IBus TryGetBus()
    {
        using var scope = ScopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<IBus>();
    }

    private async Task PublishActivity(
        ScraperActivitySeverity severity,
        string message,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var bus = TryGetBus();
            if (bus is null)
                return;

            await bus.Publish(
                new ScraperActivity(
                    Source: WorkerName,
                    Severity: severity,
                    Message: message,
                    Timestamp: DateTimeOffset.UtcNow,
                    CorrelationId: Guid.NewGuid().ToString()
                ),
                cancellationToken
            );
        }
        catch (OperationCanceledException) when (IsStopping(cancellationToken))
        {
            // Shutting down — swallow.
        }
        catch (Exception ex)
        {
            // The activity feed is best-effort. A failure here must never
            // crash the scraper — this also covers the ObjectDisposedException
            // CreateScope() throws when the host is tearing down the root
            // provider during shutdown. Log at Debug so it shows under verbose
            // logging but doesn't pollute normal runs.
            try
            {
                Logger.LogDebug(ex, "Failed to publish ScraperActivity for {Worker}", WorkerName);
            }
            catch (Exception)
            {
                // Logging the activity failure must not escape into the cycle loop.
            }
        }
    }

    /// <summary>
    /// Wait used after a cycle that called <see cref="RequestRetrySoon"/> —
    /// e.g. a cold start where a dependency (the tracked-stock universe) isn't
    /// populated yet. Short by design so the scraper recovers in minutes
    /// instead of sleeping the full <see cref="SleepInterval"/>.
    /// </summary>
    protected virtual TimeSpan NotReadyRetryInterval => TimeSpan.FromMinutes(2);

    /// <summary>
    /// Marks the just-finished cycle as a no-op caused by a not-yet-ready
    /// dependency, so the loop waits <see cref="NotReadyRetryInterval"/>
    /// instead of <see cref="SleepInterval"/>. Reset at the start of each cycle.
    /// </summary>
    protected void RequestRetrySoon() => _retrySoonRequested = true;

    /// <summary>
    /// Wait used after a cycle that called <see cref="RequestImmediateContinuation"/> —
    /// e.g. a backfill that filled its batch and still has a backlog queued. Short by
    /// design so a large backlog drains in successive bursts instead of one batch every
    /// <see cref="SleepInterval"/>, while a brief gap between cycles still yields the
    /// shared upstream budget to latency-sensitive workers.
    /// </summary>
    protected virtual TimeSpan ContinuationInterval => TimeSpan.FromSeconds(30);

    /// <summary>
    /// Marks the just-finished cycle as having more work immediately available, so the
    /// loop waits <see cref="ContinuationInterval"/> instead of <see cref="SleepInterval"/>.
    /// Reset at the start of each cycle, and outranked by <see cref="RequestRetrySoon"/> —
    /// a not-yet-ready dependency is a reason to back off, not to press on.
    /// </summary>
    protected void RequestImmediateContinuation() => _continuationRequested = true;

    /// <summary>
    /// Base wait after a cycle that FAULTED (DoWork threw). Short by design so a transient
    /// dependency outage — e.g. the database bouncing during a deploy — costs minutes, not
    /// the full <see cref="SleepInterval"/>. The wait grows exponentially per consecutive
    /// failure (see <see cref="ErrorBackoff"/>), capped by <see cref="MaxErrorBackoffInterval"/>,
    /// and a clean cycle resets the streak. Without this a single throw parked the worker for
    /// a whole <see cref="SleepInterval"/> (up to hours), abandoning any backlog it was draining.
    /// </summary>
    protected virtual TimeSpan ErrorBackoffInterval => TimeSpan.FromMinutes(1);

    /// <summary>
    /// Upper bound for the exponential <see cref="ErrorBackoffInterval"/> growth. A faulted cycle
    /// never waits longer than this — nor longer than <see cref="SleepInterval"/>, whichever is
    /// smaller — so a prolonged outage backs off in bounded steps instead of hammering.
    /// </summary>
    protected virtual TimeSpan MaxErrorBackoffInterval => TimeSpan.FromMinutes(15);

    /// <summary>
    /// Number of consecutive faulted cycles a streak must reach before it is persisted to the
    /// Errors table. Default 1 — the first faulted cycle is reported immediately (the long-standing
    /// behavior). A worker whose dependency restarts routinely — e.g. the embeddings processor,
    /// whose vLLM sidecar is recycled by autoheal and then reloads its model over a cycle or two —
    /// raises this so a brief, self-healing blip logs a warning and backs off (still retrying via
    /// <see cref="ErrorBackoff"/>) WITHOUT flooding the Errors page. Only a streak that reaches the
    /// threshold records a single Error row for the episode; once recorded the rest of the streak
    /// stays warnings, and a clean cycle resets the streak. Live liveness is unaffected — the
    /// "cycle failed" activity row is still published every faulted cycle regardless of this.
    /// </summary>
    protected virtual int ErrorReportThreshold => 1;

    protected BaseScraperWorker(
        ILogger logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter
    )
    {
        Logger = logger;
        ScopeFactory = scopeFactory;
        ErrorReporter = errorReporter;
    }

    protected async Task RunImport<TImporter>(CancellationToken stoppingToken)
        where TImporter : IImporter
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var importer = scope.ServiceProvider.GetRequiredService<TImporter>();
        await importer.Import(stoppingToken);
    }

    /// <summary>The clock the pauses between a step's attempts run on.</summary>
    protected virtual TimeProvider StepClock => TimeProvider.System;

    /// <summary>
    /// Runs the cycle as named steps in a stored round, so a restart continues where the last
    /// process stopped (see <see cref="WorkerStepLedger"/>). A round that ends without some of its
    /// steps is not recorded as a completed cycle.
    /// </summary>
    protected async Task<WorkerStepRound> RunSteps(
        IReadOnlyList<WorkerStep> steps,
        CancellationToken stoppingToken
    )
    {
        var ledger = new WorkerStepLedger(
            WorkerName,
            steps,
            ScopeFactory,
            Logger,
            (step, exception) =>
                ErrorReporter.Report(ErrorSource, $"{WorkerName}.{step}", exception),
            StepClock
        );
        var round = await ledger.Run(stoppingToken);
        _stepsUnfinished = round.End != WorkerStepRoundEnd.Complete;
        return round;
    }

    protected bool IsStopping(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested || _hostStopping.IsCancellationRequested;

    private CancellationToken ResolveHostStopping()
    {
        try
        {
            using var scope = ScopeFactory?.CreateScope();
            return scope
                    ?.ServiceProvider?.GetService<IHostApplicationLifetime>()
                    ?.ApplicationStopping
                ?? CancellationToken.None;
        }
        catch (ObjectDisposedException)
        {
            return CancellationToken.None;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _hostStopping = ResolveHostStopping();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken,
            _hostStopping
        );
        var token = linked.Token;
        using var _ = WorkerLane.Enter(GetType(), token);
        if (!ValidateConfiguration())
            return;

        // One-off stagger before the first cycle. Workers sharing a rate-limited
        // upstream (SEC EDGAR) use this so they don't all fire at deploy time and
        // exhaust the shared request budget — see the SEC scrapers' StartupDelay.
        if (StartupDelay > TimeSpan.Zero)
        {
            Logger.LogInformation(
                "{Worker} staggering startup by {Delay}",
                WorkerName,
                FormatInterval(StartupDelay)
            );
        }
        try
        {
            await DelayStartup(token);
            if (SkipStartupCycleWhenFresh)
                await SkipStartupCycleIfFresh(token);
            if (PacedOnStartup)
                await PaceStartup(token);
        }
        catch (OperationCanceledException) when (IsStopping(token))
        {
            return;
        }
        catch (ObjectDisposedException) when (IsStopping(token))
        {
            return;
        }

        while (!IsStopping(token))
        {
            TimeSpan interval;
            var cycleSlot = WorkerCycleGate.NoOpPermit;
            if (UsesCycleGate)
            {
                try
                {
                    cycleSlot = await AcquireCycleGate(token);
                }
                catch (OperationCanceledException) when (IsStopping(token))
                {
                    return;
                }
                catch (ObjectDisposedException) when (IsStopping(token))
                {
                    return;
                }
            }

            using (cycleSlot)
            {
                Logger.LogInformation(
                    "{Worker} running at: {Time}",
                    WorkerName,
                    DateTimeOffset.Now
                );
                _retrySoonRequested = false;
                _continuationRequested = false;
                _stepsUnfinished = false;
                var faulted = false;

                await PublishActivity(ScraperActivitySeverity.Info, "cycle started", token);

                try
                {
                    await DoWork(token);
                }
                catch (OperationCanceledException) when (IsStopping(token))
                {
                    Logger.LogInformation("{Worker} cancelled", WorkerName);
                    await PublishActivity(
                        ScraperActivitySeverity.Warn,
                        "cancelled",
                        CancellationToken.None
                    );
                    return;
                }
                catch (Exception ex) when (IsStopping(token))
                {
                    // Teardown can surface a non-cancellation fault (a disposed provider, a per-item
                    // catch that stands down for shutdown); the next run retries the work, so it
                    // never reaches the Errors page.
                    Logger.LogWarning(ex, "{Worker} cycle interrupted by shutdown", WorkerName);
                    await PublishActivity(
                        ScraperActivitySeverity.Warn,
                        "cancelled",
                        CancellationToken.None
                    );
                    return;
                }
                catch (Exception ex)
                {
                    // A faulted cycle backs off briefly and retries instead of sleeping the full
                    // SleepInterval — a transient outage (e.g. the DB bouncing during a deploy)
                    // must not park the worker for hours. ErrorReporter.Report is best-effort and
                    // never throws, so the backoff path below always runs.
                    faulted = true;
                    _consecutiveFailures++;

                    // A streak only lands in the Errors table once it reaches ErrorReportThreshold
                    // (default 1 → the first fault), and only once per streak. Below the threshold —
                    // a brief, self-healing blip on a worker that opts into a higher threshold — we
                    // log a warning and let the backoff retry, keeping transient restarts out of the
                    // Errors page operators watch for real defects. A clean cycle resets the streak.
                    // A cancellation must not consume the once-per-streak flag: ErrorReporter
                    // drops OperationCanceledException by type, so "reporting" it would write
                    // nothing yet still mask a later genuine fault in the same streak.
                    try
                    {
                        if (
                            _consecutiveFailures >= ErrorReportThreshold
                            && !_errorReportedForStreak
                            && ex is not OperationCanceledException
                        )
                        {
                            _errorReportedForStreak = true;
                            Logger.LogCritical(ex, "Critical error in {Worker}", WorkerName);
                            // ErrorReporter publishes its own ScraperActivity with the same
                            // source + the error message, so the activity feed gets a row
                            // without double-emitting here.
                            await ErrorReporter.Report(ErrorSource, $"{WorkerName}.DoWork", ex);
                        }
                        else
                        {
                            Logger.LogWarning(
                                ex,
                                "{Worker} cycle faulted ({Failures} in a row; reports at {Threshold})",
                                WorkerName,
                                _consecutiveFailures,
                                ErrorReportThreshold
                            );
                        }
                    }
                    catch (Exception)
                    {
                        // A secondary failure while logging or reporting must not skip backoff.
                    }
                }

                if (faulted)
                {
                    interval = ErrorBackoff();
                    try
                    {
                        Logger.LogWarning(
                            "{Worker} cycle failed ({Failures} in a row); backing off {Interval} before retry",
                            WorkerName,
                            _consecutiveFailures,
                            FormatInterval(interval)
                        );
                        await PublishActivity(
                            ScraperActivitySeverity.Warn,
                            $"cycle failed, retrying in {FormatInterval(interval)}",
                            token
                        );
                    }
                    catch (Exception)
                    {
                        // Formatting, logging, or publishing the fault must not skip backoff.
                    }
                }
                else
                {
                    // A clean cycle clears the failure streak, so the next fault starts
                    // again from the base ErrorBackoffInterval and a fresh report streak.
                    _consecutiveFailures = 0;
                    _errorReportedForStreak = false;
                    if (_retrySoonRequested)
                    {
                        interval = NotReadyRetryInterval;
                        Logger.LogInformation(
                            "{Worker} not ready (dependency pending); retrying in {Interval}",
                            WorkerName,
                            interval
                        );
                        await PublishActivity(
                            ScraperActivitySeverity.Warn,
                            $"not ready, retrying in {FormatInterval(interval)}",
                            token
                        );
                    }
                    else if (_continuationRequested)
                    {
                        interval = ContinuationInterval;
                        Logger.LogInformation(
                            "{Worker} has more work queued; continuing in {Interval}",
                            WorkerName,
                            interval
                        );
                        await PublishActivity(
                            ScraperActivitySeverity.Info,
                            $"more work queued, continuing in {FormatInterval(interval)}",
                            token
                        );
                    }
                    else if (_stepsUnfinished)
                    {
                        interval = SleepInterval;
                        Logger.LogWarning(
                            "{Worker} cycle ended with unfinished steps. Sleeping for {Interval}",
                            WorkerName,
                            interval
                        );
                        await PublishActivity(
                            ScraperActivitySeverity.Warn,
                            $"cycle ended with unfinished steps, sleeping {FormatInterval(interval)}",
                            token
                        );
                    }
                    else
                    {
                        interval = SleepInterval;
                        if (SkipStartupCycleWhenFresh)
                        {
                            try
                            {
                                await RecordCycleCompletion(token);
                            }
                            catch (OperationCanceledException) when (IsStopping(token))
                            {
                                return;
                            }
                        }
                        Logger.LogInformation(
                            "{Worker} cycle complete. Sleeping for {Interval}",
                            WorkerName,
                            interval
                        );
                        await PublishActivity(
                            ScraperActivitySeverity.Info,
                            $"cycle complete, sleeping {FormatInterval(interval)}",
                            token
                        );
                    }
                }
            }

            try
            {
                await WaitForNextCycle(interval, token);
            }
            catch (OperationCanceledException) when (IsStopping(token))
            {
                return;
            }
        }
    }

    private static string FormatInterval(TimeSpan interval)
    {
        if (interval.TotalHours >= 1)
            return $"{interval.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)}h";
        if (interval.TotalMinutes >= 1)
            return $"{interval.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)}m";
        return $"{interval.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)}s";
    }

    /// <summary>
    /// Exponential backoff for consecutive faulted cycles: <see cref="ErrorBackoffInterval"/>
    /// doubled once per consecutive failure, capped at the smaller of <see cref="SleepInterval"/>
    /// and <see cref="MaxErrorBackoffInterval"/>. Called with <see cref="_consecutiveFailures"/>
    /// already incremented, so the first failure waits exactly one base interval.
    /// </summary>
    private TimeSpan ErrorBackoff()
    {
        var cap = SleepInterval < MaxErrorBackoffInterval ? SleepInterval : MaxErrorBackoffInterval;
        // Cap the doublings so the shift can't overflow a long; this is far past the cap anyway.
        var doublings = Math.Min(_consecutiveFailures - 1, 16);
        var scaledTicks = ErrorBackoffInterval.Ticks * (1L << doublings);
        return TimeSpan.FromTicks(Math.Min(scaledTicks, cap.Ticks));
    }

    /// <summary>
    /// Waits between cycles. Default is a plain delay; a worker can override to
    /// also wake early on an external signal (e.g. <c>HoldingsScraperWorker</c>
    /// waking on a CUSIP-change rescan request).
    /// </summary>
    protected virtual Task WaitForNextCycle(TimeSpan interval, CancellationToken stoppingToken) =>
        Task.Delay(interval, stoppingToken);

    /// <summary>
    /// One-off delay before the first cycle (default none). Lets workers that
    /// share a rate-limited upstream be staggered at startup so they don't all
    /// fire at once — the SEC scrapers set this so the lighter, time-sensitive
    /// 13F real-time sweep gets the SEC request budget first after a deploy.
    /// </summary>
    protected virtual TimeSpan StartupDelay => TimeSpan.Zero;

    /// <summary>Awaits <see cref="StartupDelay"/>; overridable so tests can gate it deterministically.</summary>
    protected virtual Task DelayStartup(CancellationToken stoppingToken) =>
        StartupDelay > TimeSpan.Zero ? Task.Delay(StartupDelay, stoppingToken) : Task.CompletedTask;

    /// <summary>
    /// Opt in for heavy database-scanning, backfill, reprocess, and local parse sweeps so slow
    /// external crawlers do not occupy shared cycle slots while waiting on remote hosts.
    /// </summary>
    protected virtual bool UsesCycleGate => false;

    /// <summary>
    /// Smooths the initial burst after a host restart across all workers; latency-sensitive
    /// real-time sweeps opt out so they start without queueing behind background workers.
    /// </summary>
    protected virtual bool PacedOnStartup => true;

    protected virtual WorkerCycleGate ResolveCycleGate()
    {
        try
        {
            using var scope = ScopeFactory?.CreateScope();
            return scope?.ServiceProvider?.GetService<WorkerCycleGate>();
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    protected ValueTask<IDisposable> AcquireCycleGate(CancellationToken cancellationToken)
    {
        var gate = ResolveCycleGate();
        return gate is null
            ? ValueTask.FromResult(WorkerCycleGate.NoOpPermit)
            : gate.Acquire(cancellationToken);
    }

    protected bool TryAcquireCycleGate(out IDisposable permit)
    {
        var gate = ResolveCycleGate();
        if (gate is null)
        {
            permit = WorkerCycleGate.NoOpPermit;
            return true;
        }

        return gate.TryAcquire(out permit);
    }

    protected virtual Task PaceStartup(CancellationToken stoppingToken)
    {
        var gate = ResolveCycleGate();
        return gate is null ? Task.CompletedTask : gate.PaceStartup(stoppingToken);
    }

    protected virtual bool ValidateConfiguration() => true;

    /// <summary>
    /// Opt in when <see cref="SleepInterval"/> is the lane's real cadence and a cycle is
    /// idempotent: a restart then skips the first cycle while the last completed one (a
    /// <see cref="WorkerCycle"/> row) is younger than the interval, since deploys restart the
    /// worker far more often than most lanes sleep. Only a cycle that would sleep the full
    /// interval is recorded; a not-ready retry or a queued continuation is not a completion.
    /// The skip waits through <see cref="WaitForNextCycle"/>, so work a lane does between cycles
    /// goes on during it, and a lane that wakes early on a signal runs its first cycle then.
    /// </summary>
    protected virtual bool SkipStartupCycleWhenFresh => false;

    protected virtual async Task<DateTimeOffset?> ReadLastCycleCompletion(
        CancellationToken stoppingToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var cycles = scope.ServiceProvider.GetService<WorkerCycleRepository>();
        if (cycles is null)
        {
            Logger.LogWarning(
                "{Worker} skips fresh startup cycles but no WorkerCycleRepository is registered",
                WorkerName
            );
            return null;
        }
        return await cycles.GetCompletedAt(WorkerName, stoppingToken);
    }

    protected virtual async Task WriteCycleCompletion(
        DateTimeOffset completedAt,
        CancellationToken stoppingToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var cycles = scope.ServiceProvider.GetService<WorkerCycleRepository>();
        if (cycles is not null)
            await cycles.MarkCompleted(WorkerName, completedAt, stoppingToken);
    }

    // The stamp is best-effort both ways: a database fault must never park or fault the lane.
    private async Task SkipStartupCycleIfFresh(CancellationToken stoppingToken)
    {
        DateTimeOffset? completedAt;
        try
        {
            completedAt = await ReadLastCycleCompletion(stoppingToken);
        }
        catch (OperationCanceledException) when (IsStopping(stoppingToken))
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(
                ex,
                "{Worker} could not read its last cycle completion; running the startup cycle",
                WorkerName
            );
            return;
        }
        if (completedAt is not { } completed)
            return;
        // A stamp from the future (clock skew) counts as just completed.
        var age = DateTimeOffset.UtcNow - completed;
        if (age < TimeSpan.Zero)
            age = TimeSpan.Zero;
        if (age >= SleepInterval)
            return;
        var remaining = SleepInterval - age;
        Logger.LogInformation(
            "{Worker} completed a cycle {Age} ago; skipping the startup cycle for {Interval}",
            WorkerName,
            FormatInterval(age),
            FormatInterval(remaining)
        );
        await WaitForNextCycle(remaining, stoppingToken);
    }

    private async Task RecordCycleCompletion(CancellationToken stoppingToken)
    {
        try
        {
            await WriteCycleCompletion(DateTimeOffset.UtcNow, stoppingToken);
        }
        catch (OperationCanceledException) when (IsStopping(stoppingToken))
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{Worker} could not record its cycle completion", WorkerName);
        }
    }

    /// <summary>
    /// Startup gate shared by every SEC-EDGAR-backed scraper: SEC 403-bans a
    /// source whose User-Agent carries no contact email, so a worker with no
    /// usable <c>Sec:ContactEmail</c> must not loop uselessly. Logs a warning and
    /// returns false when the value is absent; returns true otherwise.
    /// </summary>
    /// <param name="treatWhitespaceAsAbsent">
    /// When true a whitespace-only value also fails the gate (its User-Agent
    /// would carry no real contact). Workers disagree on this today — the SEC
    /// scrapers accept whitespace while the Holdings/financial-facts scrapers
    /// reject it — so callers pass their current behavior explicitly to keep it.
    /// </param>
    protected bool ValidateSecContactEmail(
        IConfiguration configuration,
        string label,
        bool treatWhitespaceAsAbsent
    )
    {
        var email = configuration["Sec:ContactEmail"];
        var absent = treatWhitespaceAsAbsent
            ? string.IsNullOrWhiteSpace(email)
            : string.IsNullOrEmpty(email);
        if (absent)
        {
            Logger.LogWarning(
                "{Label} stopped: SEC_CONTACT_EMAIL not configured. Set it in your .env file.",
                label
            );
            return false;
        }
        return true;
    }

    protected abstract Task DoWork(CancellationToken stoppingToken);
}
