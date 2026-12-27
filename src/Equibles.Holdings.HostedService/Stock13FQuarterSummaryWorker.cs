using System.Diagnostics;
using Equibles.Core.Configuration;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Microsoft.Extensions.Options;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// Follows the published 13F stock-activity snapshots, in small resumable batches. A busy or old
/// worker cannot delay snapshot publication: readers use the source until an exact book exists.
/// </summary>
public class Stock13FQuarterSummaryWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<WorkerOptions> options,
    ILogger<Stock13FQuarterSummaryWorker> logger
) : BackgroundService
{
    // The largest round measured: with the largest books it takes about 2.5 seconds, and their rows stay locked as long.
    private const int MaxBooksPerRound = 24;

    private static readonly TimeSpan Busy = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Unavailable = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var books = Math.Clamp(options.Value.HoldingsQuarterBooksPerRound, 1, MaxBooksPerRound);
        using var timer = new PeriodicTimer(Idle);
        bool? supported = null;
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var started = Stopwatch.GetTimestamp();
                var batch = await scope
                    .ServiceProvider.GetRequiredService<Stock13FQuarterSummaryRepository>()
                    .RefreshBatch(books, stoppingToken);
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

                timer.Period = UntilNextRound(batch, books);
                if (batch.Published + batch.Oversized + batch.Retired > 0)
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
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !stoppingToken.IsCancellationRequested
                )
            {
                timer.Period = Unavailable;
                logger.LogError(
                    exception,
                    "13F quarter books could not refresh; retrying next batch"
                );
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // A round with room left has taken every book due, and checking them all again would cost more than it finds.
    internal static TimeSpan UntilNextRound(Stock13FQuarterSummaryBatch batch, int books) =>
        !batch.Supported ? Unavailable
        : batch.BooksProbed >= books || batch.Retired > 0 ? Busy
        : Idle;
}
