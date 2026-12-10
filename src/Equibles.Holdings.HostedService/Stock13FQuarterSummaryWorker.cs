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
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope
                    .ServiceProvider.GetRequiredService<Stock13FQuarterSummaryRepository>()
                    .RefreshBatch(stoppingToken);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !stoppingToken.IsCancellationRequested
                )
            {
                logger.LogError(
                    exception,
                    "13F quarter books could not refresh; retrying next batch"
                );
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
