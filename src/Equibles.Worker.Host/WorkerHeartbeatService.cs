using Microsoft.Extensions.Options;

namespace Equibles.Worker.Host;

/// <summary>
/// Writes a monotonic heartbeat so the container health probe can tell a live thread pool
/// from a process that is still running after work has stopped. A beat is skipped when GC
/// pause time consumes most of the interval, so a GC death spiral stalls the counter and
/// the probe can restart the container. A wedge that leaves the thread pool free while only
/// one worker lane stalls will not stall this heartbeat.
/// </summary>
public sealed class WorkerHeartbeatService : BackgroundService
{
    private readonly WorkerHeartbeatOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly IGcPauseDuration _gcPauseDuration;
    private readonly ILogger<WorkerHeartbeatService> _logger;
    private long _counter;
    private TimeSpan _lastPause;
    private DateTimeOffset _lastBeatAt;

    public WorkerHeartbeatService(
        IOptions<WorkerHeartbeatOptions> options,
        TimeProvider timeProvider,
        IGcPauseDuration gcPauseDuration,
        ILogger<WorkerHeartbeatService> logger
    )
    {
        _options = options.Value;
        _timeProvider = timeProvider;
        _gcPauseDuration = gcPauseDuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ClearStaleState();
        _lastPause = _gcPauseDuration.GetTotalPauseDuration();
        _lastBeatAt = _timeProvider.GetUtcNow();
        WriteHeartbeat();

        using var timer = new PeriodicTimer(ResolveInterval(_options.Interval), _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Beat();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    // PeriodicTimer rejects a non-positive period and one longer than int.MaxValue ms.
    // An invalid WorkerHeartbeat__Interval must not throw and stop the host.
    private static TimeSpan ResolveInterval(TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero || interval.TotalMilliseconds > int.MaxValue)
        {
            return TimeSpan.FromSeconds(15);
        }

        return interval;
    }

    private void Beat()
    {
        var now = _timeProvider.GetUtcNow();
        var pause = _gcPauseDuration.GetTotalPauseDuration();
        var elapsed = now - _lastBeatAt;
        var pauseDelta = pause - _lastPause;
        _lastPause = pause;
        _lastBeatAt = now;

        // Compare the pause delta, not lifetime PauseTimePercentage: only the current
        // interval says whether this process is stuck collecting instead of working.
        if (
            elapsed > TimeSpan.Zero
            && pauseDelta > TimeSpan.FromTicks((long)(elapsed.Ticks * _options.GcPauseSkipRatio))
        )
        {
            return;
        }

        WriteHeartbeat();
    }

    private void WriteHeartbeat()
    {
        _counter++;
        var path = _options.Path;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, $"{Environment.ProcessId} {_counter}\n");
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or NotSupportedException
                        or ArgumentException
            )
        {
            _counter--;
            _logger.LogWarning(ex, "Worker heartbeat write failed for {Path}", path);
        }
    }

    private void ClearStaleState()
    {
        var path = _options.Path;
        var directory = Path.GetDirectoryName(path);
        TryDelete(path);
        TryDelete(path + ".tmp");
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        TryDelete(Path.Join(directory, "worker-healthcheck.state"));
        TryDelete(Path.Join(directory, "worker-healthcheck.state.tmp"));
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
            when (ex
                    is IOException
                        or UnauthorizedAccessException
                        or NotSupportedException
                        or ArgumentException
            )
        {
            // A leftover file is overwritten on the next successful beat.
        }
    }
}
