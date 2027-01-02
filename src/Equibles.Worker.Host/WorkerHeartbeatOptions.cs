namespace Equibles.Worker.Host;

/// <summary>
/// Cadence and file location for <see cref="WorkerHeartbeatService"/>.
/// Tests override the interval, clock, and path; production uses the defaults.
/// </summary>
public class WorkerHeartbeatOptions
{
    public const string SectionName = "WorkerHeartbeat";

    /// <summary>How often the heartbeat counter advances while the thread pool is free.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Heartbeat file. The default lives in <c>/dev/shm</c>, which is recreated on container
    /// restart; <c>/tmp</c> can survive a restart and leave a stale PID and counter.
    /// </summary>
    public string Path { get; set; } = "/dev/shm/worker-heartbeat";

    /// <summary>
    /// Skip a beat when the GC pause delta exceeds this fraction of the elapsed beat interval.
    /// Lifetime pause percentage is the wrong signal: a long-lived process can look healthy
    /// after hours of earlier pauses.
    /// </summary>
    public double GcPauseSkipRatio { get; set; } = 0.8;
}
