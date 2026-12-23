using Equibles.Holdings.Repositories;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// Keeps the holder list's change log trustworthy and small. Every minute it beats the writer
/// heartbeat, which turns caching on for readers: this release commits each 13F rollup with its
/// positions, so only while it runs do the digests move with every write a list shows. A worker
/// that stops withdraws the beat, and one that dies lets it lapse, so a rollback stops caching by
/// itself. Every fifth beat it also compacts the log, which the digest read sums on each request.
/// </summary>
public class HolderListChangeWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HolderListChangeWorker> _logger;

    // Virtual seams so tests can collapse the waits without changing production behaviour.
    protected virtual TimeSpan HeartbeatInterval => TimeSpan.FromMinutes(1);
    protected virtual int BeatsPerCompaction => 5;

    public HolderListChangeWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<HolderListChangeWorker> logger
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        for (var beat = 0; !stoppingToken.IsCancellationRequested; beat++)
        {
            await Tick(beat % BeatsPerCompaction == 0, stoppingToken);
            try
            {
                await Task.Delay(HeartbeatInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    // One beat, and compaction when due; a failed step logs and leaves the next tick to retry.
    internal async Task Tick(bool compact, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var changes = scope.ServiceProvider.GetRequiredService<HolderListChangeRepository>();
        try
        {
            await changes.Heartbeat(cancellationToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            _logger.LogError(exception, "Holder list writer heartbeat failed; retrying next beat");
        }
        if (!compact)
            return;
        try
        {
            await changes.Compact(cancellationToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            _logger.LogError(
                exception,
                "Holder list change log compaction failed; retrying next interval"
            );
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<HolderListChangeRepository>()
                .RetireHeartbeat(cancellationToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested
            )
        {
            // The beat then lapses within its lease instead.
            _logger.LogWarning(exception, "Holder list writer heartbeat was not withdrawn");
        }
    }
}
