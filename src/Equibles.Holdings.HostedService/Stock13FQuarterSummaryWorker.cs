using System.Diagnostics;
using Equibles.Holdings.Repositories;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// Follows the published 13F stock-activity snapshots, in small resumable batches. A busy or old
/// worker cannot delay snapshot publication: readers use the source until an exact book exists.
/// </summary>
public class Stock13FQuarterSummaryWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<Stock13FQuarterSummaryWorker> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var busy = TimeSpan.FromSeconds(5);
        var idle = TimeSpan.FromMinutes(1);
        var unavailable = TimeSpan.FromMinutes(5);
        using var timer = new PeriodicTimer(idle);
        bool? supported = null;
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var started = Stopwatch.GetTimestamp();
                var batch = await scope
                    .ServiceProvider.GetRequiredService<Stock13FQuarterSummaryRepository>()
                    .RefreshBatch(stoppingToken);
                if (supported != batch.Supported)
                {
                    supported = batch.Supported;
                    if (batch.Supported)
                        logger.LogInformation("13F quarter book refresh is ready");
                    else
                        logger.LogInformation(
                            "13F quarter book refresh is waiting for its schema and triggers"
                        );
                }

                if (!batch.Supported)
                {
                    timer.Period = unavailable;
                }
                else if (batch.Published + batch.Oversized + batch.Retired > 0)
                {
                    timer.Period = busy;
                    logger.LogInformation(
                        "13F quarter books published {Published}, oversized {Oversized}, retired {Retired}, probes {BooksProbed}, position lines {PositionLines}, duration {ElapsedMs} ms",
                        batch.Published,
                        batch.Oversized,
                        batch.Retired,
                        batch.BooksProbed,
                        batch.PositionLines,
                        (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
                    );
                }
                else
                {
                    timer.Period = idle;
                }
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !stoppingToken.IsCancellationRequested
                )
            {
                timer.Period = unavailable;
                logger.LogError(
                    exception,
                    "13F quarter books could not refresh; retrying next batch"
                );
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
