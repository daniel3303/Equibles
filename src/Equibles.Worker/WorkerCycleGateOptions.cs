namespace Equibles.Worker;

/// <summary>
/// Process-wide concurrency and startup-pacing limits for <see cref="WorkerCycleGate"/>.
/// Zero or negative values disable each limit so unconfigured hosts run without throttling.
/// </summary>
public class WorkerCycleGateOptions
{
    public int MaxConcurrentCycles { get; set; } = 0;

    public int StartupPaceIntervalMilliseconds { get; set; } = 0;
}
