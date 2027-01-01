namespace Equibles.TestSupport;

/// <summary>A clock whose waits pass at once: a timer moves it on by the wait and fires.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    /// <summary>Every wait asked for, in order.</summary>
    public List<TimeSpan> Waits { get; } = [];

    /// <summary>Runs when a wait begins.</summary>
    public Action OnWait { get; set; }

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object state,
        TimeSpan dueTime,
        TimeSpan period
    )
    {
        Waits.Add(dueTime);
        _now += dueTime;
        OnWait?.Invoke();
        return System.CreateTimer(callback, state, TimeSpan.Zero, period);
    }
}
