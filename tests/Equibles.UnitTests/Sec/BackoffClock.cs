namespace Equibles.UnitTests.Sec;

/// <summary>
/// A clock whose waits pass at once, each moving it on by the time asked for. The wall clock can be
/// set back on its own, as a time sync does, while elapsed time only grows.
/// </summary>
internal sealed class BackoffClock(DateTimeOffset start) : TimeProvider
{
    private long _elapsedTicks;

    public TimeSpan Elapsed => TimeSpan.FromTicks(Volatile.Read(ref _elapsedTicks));

    public TimeSpan WallOffset { get; set; }

    /// <summary>Runs once a wait has passed, just before it completes.</summary>
    public Action OnWait { get; set; }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Volatile.Read(ref _elapsedTicks);

    public override DateTimeOffset GetUtcNow() => start + Elapsed + WallOffset;

    public void Advance(TimeSpan time) => Interlocked.Add(ref _elapsedTicks, time.Ticks);

    public override ITimer CreateTimer(
        TimerCallback callback,
        object state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        Advance(dueTime);
        OnWait?.Invoke();
        return System.CreateTimer(callback, state, TimeSpan.Zero, period);
    }
}
