using Microsoft.Extensions.Logging;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient
{
    // Flows through the DI scopes the caller opens, each with a client of its own, and into any work
    // the caller leaves running, which is why a disposed scope is ignored.
    private static readonly AsyncLocal<BackoffWork> AmbientBackoffWork = new();

    private static BackoffWork ActiveBackoffWork =>
        AmbientBackoffWork.Value is { IsClosed: false } active ? active : null;

    /// <summary>
    /// How often the calling flow's scope has started its work, zero outside one. A caller that sees the
    /// count change across a request knows that other work ran while it waited.
    /// </summary>
    public static int TransientBackoffRuns => ActiveBackoffWork?.Runs ?? 0;

    /// <summary>
    /// Until the returned scope is disposed, a request of the calling flow that waits out a 5xx answer
    /// or a transport failure runs <paramref name="work"/> at once and then every
    /// <paramref name="interval"/>, one run at a time and always on the waiting flow. The wait is never
    /// shorter for it, and longer only when a run outlasts it. A run that fails is logged and the
    /// request goes on. Requests the run itself makes wait as usual. Rate-limit pauses and archive
    /// slices never run it. Every other request in the scope also stops with <paramref name="stopping"/>.
    /// </summary>
    public static IDisposable RunDuringTransientBackoffs(
        Func<Task> work,
        TimeSpan interval,
        CancellationToken stopping
    )
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        return new BackoffWork(work, interval, stopping);
    }

    private Task PauseTransient(
        ArchiveRequestLane.ArchiveRequest archive,
        TimeSpan delay,
        CancellationToken cancellationToken
    )
    {
        if (archive != null)
            return archive.Pause(delay, cancellationToken);
        return delay > TimeSpan.Zero && ActiveBackoffWork is { Run: not null } work
            ? PauseWithWork(work, delay, cancellationToken)
            : Task.Delay(delay, _clock, cancellationToken);
    }

    private async Task PauseWithWork(
        BackoffWork work,
        TimeSpan delay,
        CancellationToken cancellationToken
    )
    {
        // Measured from the start, so time the work takes counts towards the wait.
        var started = _clock.GetTimestamp();
        // A timer can wake late, and a retry that is due must not wait for another run.
        while (_clock.GetElapsedTime(started) < delay)
        {
            await RunBackoffWork(work, cancellationToken);
            var left = delay - _clock.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
                return;
            var isLast = left <= work.Interval;
            // Timers drop fractions of a millisecond, which would send the retry early.
            var wait = Math.Ceiling((isLast ? left : work.Interval).TotalMilliseconds);
            await Task.Delay(TimeSpan.FromMilliseconds(wait), _clock, cancellationToken);
            if (isLast)
                return;
        }
    }

    private async Task RunBackoffWork(BackoffWork work, CancellationToken cancellationToken)
    {
        // The stop may have come before the wait began, and nothing new may start after it.
        cancellationToken.ThrowIfCancellationRequested();
        // Another request of the same scope may be running it.
        if (work.Run is not { } run || !work.TryStart())
            return;
        try
        {
            // The run's own requests must not run the work again, and they stop with the request that
            // waits, since nothing else would tell them that its caller gave up.
            using var nested = new BackoffWork(null, TimeSpan.Zero, cancellationToken);
            await run();
        }
        // The run's failures are its own, except running out of memory, which nothing may carry on after,
        // and the cancellation of a real stop. A time-out inside the run is no stop.
        catch (Exception ex)
            when (ex is not OutOfMemoryException
                && (
                    ex is not OperationCanceledException
                    || !cancellationToken.IsCancellationRequested
                )
            )
        {
            if (!cancellationToken.IsCancellationRequested)
                _logger.LogWarning(
                    ex,
                    "Work run during a SEC EDGAR backoff failed, and the waiting request goes on"
                );
        }
        finally
        {
            work.Finish();
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class BackoffWork : IDisposable
    {
        private readonly BackoffWork _previous;
        private volatile bool _closed;
        private int _running;
        private int _runs;

        public BackoffWork(Func<Task> run, TimeSpan interval, CancellationToken stopping)
        {
            Run = run;
            Interval = interval;
            Stopping = stopping;
            _previous = AmbientBackoffWork.Value;
            AmbientBackoffWork.Value = this;
        }

        /// <summary>Null inside a run, whose requests wait as usual, and once disposed.</summary>
        public Func<Task> Run { get; private set; }
        public TimeSpan Interval { get; }
        public CancellationToken Stopping { get; }
        public bool IsClosed => _closed;
        public int Runs => Volatile.Read(ref _runs);

        public bool TryStart()
        {
            if (_closed || Interlocked.CompareExchange(ref _running, 1, 0) != 0)
                return false;
            Interlocked.Increment(ref _runs);
            return true;
        }

        public void Finish() => Volatile.Write(ref _running, 0);

        public void Dispose()
        {
            _closed = true;
            // A context captured inside the scope outlives it, and must not keep the caller's objects alive.
            Run = null;
            // A disposal from another flow must not replace what that flow has set.
            if (AmbientBackoffWork.Value == this)
                AmbientBackoffWork.Value = _previous;
        }
    }
}
