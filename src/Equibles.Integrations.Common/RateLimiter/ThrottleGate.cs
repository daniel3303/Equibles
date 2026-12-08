using System.Net.Http.Headers;

namespace Equibles.Integrations.Common.RateLimiter;

/// <summary>
/// One host's refusals, shared by every caller that sends to it. A 429 closes the gate for the host's stated
/// Retry-After or, without one, for the schedule the gate was given, and while it is closed nothing is sent: a
/// caller waits, or gives up at once when the closure outlasts its own deadline. The first request after a closure
/// goes alone, so a renewed refusal closes the gate again before any other caller sends.
/// </summary>
public sealed class ThrottleGate
{
    private readonly TimeProvider _time;
    private readonly Func<int, TimeSpan> _headerlessPause;
    private readonly TimeSpan _ceiling;
    private readonly Lock _lock = new();
    private DateTimeOffset _closedUntil = DateTimeOffset.MinValue;

    // Refusals since the host last answered. A refusal counts only for a request let through since the latest
    // closure: one already in flight when the gate closed renews the closure but is not a new refusal.
    private int _refusals;
    private long _closure;
    private bool _probeDue;
    private bool _probing;
    private TaskCompletionSource _changed = NewSignal();
    private int _waiting;

    /// <param name="headerlessPause">How long the gate stays closed after the nth refusal in a row, counted from
    /// one, when the refusal states no Retry-After.</param>
    /// <param name="ceiling">The longest closure, whatever the host states.</param>
    public ThrottleGate(TimeProvider time, Func<int, TimeSpan> headerlessPause, TimeSpan ceiling)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(headerlessPause);
        ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, TimeSpan.Zero);
        _time = time;
        _headerlessPause = headerlessPause;
        _ceiling = ceiling;
    }

    // Callers parked at the gate right now, so a test can tell a caller that waits from one that is about to send.
    internal int Waiting => Volatile.Read(ref _waiting);

    /// <summary>The deadline for a caller that may wait this long in all; an infinite patience never expires.</summary>
    public DateTimeOffset Deadline(TimeSpan patience) =>
        patience == Timeout.InfiniteTimeSpan
            ? DateTimeOffset.MaxValue
            : _time.GetUtcNow() + patience;

    /// <summary>
    /// Waits until the caller may send, taking its turn through <paramref name="pace"/> once the gate is open.
    /// Returns null, having sent nothing, when the gate stays closed past <paramref name="deadline"/>.
    /// </summary>
    public async Task<ThrottlePass> Enter(
        DateTimeOffset deadline,
        Func<CancellationToken, Task> pace,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(pace);
        while (true)
        {
            Task changed;
            TimeSpan wait;
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                if (now < _closedUntil)
                {
                    if (_closedUntil > deadline)
                        return null;
                    wait = _closedUntil - now;
                }
                // The request out after a closure decides for everyone, so the rest wait for its answer.
                else if (_probing)
                {
                    if (now >= deadline)
                        return null;
                    wait =
                        deadline == DateTimeOffset.MaxValue
                            ? Timeout.InfiniteTimeSpan
                            : deadline - now;
                }
                else
                    wait = TimeSpan.Zero;
                changed = _changed.Task;
            }
            if (wait != TimeSpan.Zero)
            {
                await WaitFor(changed, wait, cancellationToken);
                continue;
            }
            await pace(cancellationToken);
            // The gate may have closed while the caller waited its turn, so it is checked again before the pass.
            lock (_lock)
            {
                if (_time.GetUtcNow() < _closedUntil || _probing)
                    continue;
                _probing = _probeDue;
                return new ThrottlePass(this, _closure, _probeDue);
            }
        }
    }

    internal ThrottleClosure? Refused(ThrottlePass pass, RetryConditionHeaderValue retryAfter)
    {
        TaskCompletionSource changed;
        ThrottleClosure? closure = null;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            if (pass.IsProbe)
                _probing = false;
            var current = pass.Closure == _closure;
            if (current)
            {
                _refusals++;
                _closure++;
                _probeDue = true;
            }
            var pause = Pause(retryAfter, now);
            if (now + pause > _closedUntil)
            {
                _closedUntil = now + pause;
                _probeDue = true;
            }
            if (current)
                closure = new ThrottleClosure(_refusals, pause, retryAfter);
            changed = Swap();
        }
        changed.TrySetResult();
        return closure;
    }

    internal void Answered(ThrottlePass pass)
    {
        TaskCompletionSource changed;
        lock (_lock)
        {
            if (pass.IsProbe)
                _probing = false;
            if (pass.Closure == _closure)
            {
                _refusals = 0;
                _probeDue = _time.GetUtcNow() < _closedUntil;
            }
            changed = Swap();
        }
        changed.TrySetResult();
    }

    // A pass that ends without an answer (no response, or cancellation) says nothing about the host, so another
    // caller takes the probe it held.
    internal void Released(ThrottlePass pass)
    {
        if (!pass.IsProbe)
            return;
        TaskCompletionSource changed;
        lock (_lock)
        {
            _probing = false;
            changed = Swap();
        }
        changed.TrySetResult();
    }

    private TimeSpan Pause(RetryConditionHeaderValue retryAfter, DateTimeOffset now)
    {
        var pause =
            retryAfter?.Delta ?? retryAfter?.Date - now ?? _headerlessPause(Math.Max(_refusals, 1));
        if (pause < TimeSpan.Zero)
            return TimeSpan.Zero;
        return pause > _ceiling ? _ceiling : pause;
    }

    private async Task WaitFor(Task changed, TimeSpan wait, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(changed, Task.Delay(wait, _time, stop.Token));
            await stop.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    // Called under the lock; the old signal is completed after it is released.
    private TaskCompletionSource Swap()
    {
        var changed = _changed;
        _changed = NewSignal();
        return changed;
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
