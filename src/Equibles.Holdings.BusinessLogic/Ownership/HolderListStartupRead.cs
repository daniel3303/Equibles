using System.Diagnostics;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// Runs the holder list's default read once as a host starts, on the listing most 13F filers hold
/// in the newest stored quarter, so the host's first customer read finds the read's code compiled
/// and its queries translated. It keeps nothing it read (<see cref="KeepNothingRead"/>), so no
/// later read is faster for data it left behind. A host may gate its readiness on
/// <see cref="Completion"/>.
/// </summary>
public sealed class HolderListStartupRead(
    IServiceScopeFactory scopeFactory,
    ILogger<HolderListStartupRead> logger
) : BackgroundService
{
    // A cold read takes about a second; the limit bounds how long a slow database holds readiness.
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    // Within the time limit, leaving the second read room to run.
    private static readonly TimeSpan WriterWait = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan WriterCheckInterval = TimeSpan.FromSeconds(1);

    private readonly TaskCompletionSource<HolderListStartupOutcome> _completion = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>Completes, and never faults, once the read ran, was skipped or failed.</summary>
    public Task<HolderListStartupOutcome> Completion => _completion.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = Stopwatch.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        limit.CancelAfter(TimeLimit);
        var outcome = HolderListStartupOutcome.Failed;
        try
        {
            outcome = await Run(started, limit.Token);
        }
        // A failed read only leaves the first customer read cold, so nothing but the host's own
        // stop leaves here: an escaped failure would stop the host.
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            if (limit.IsCancellationRequested)
                logger.LogWarning(
                    "Holder list start-up read failed in {ElapsedMs} ms: it ran past its time limit",
                    ElapsedMs(started)
                );
            else
                logger.LogWarning(
                    exception,
                    "Holder list start-up read failed in {ElapsedMs} ms",
                    ElapsedMs(started)
                );
        }
        finally
        {
            _completion.TrySetResult(outcome);
        }
    }

    private async Task<HolderListStartupOutcome> Run(
        long started,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var stockId = await services
            .GetRequiredService<InstitutionalHoldingRepository>()
            .GetNewestStockActivitySnapshots()
            .OrderByDescending(snapshot => snapshot.CurrentFilerCount)
            .ThenBy(snapshot => snapshot.EquityIssuerId)
            .Select(snapshot => (Guid?)snapshot.EquityIssuerId)
            .FirstOrDefaultAsync(cancellationToken);
        var stock = stockId is { } id
            ? await services
                .GetRequiredService<EquityIssuerRepository>()
                .GetByIds([id])
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        if (UsEquityDirectory.MainLine(stock) == null)
        {
            logger.LogInformation(
                "Holder list start-up read skipped in {ElapsedMs} ms: no stored 13F quarter names a listing",
                ElapsedMs(started)
            );
            return HolderListStartupOutcome.Skipped;
        }

        var ticker = UsEquityDirectory.MainLine(stock).Ticker;
        var reader = services.GetRequiredService<StockOwnershipReader>();
        var changes = services.GetService<HolderListChangeRepository>();
        Task Read() =>
            KeepNothingRead.Run(() =>
                reader.Read(stock, ticker, complete: false, cancellationToken)
            );

        // Without a live holdings writer (one restarting as this host starts) a default read skips
        // its version statements, so those wait for the writer's heartbeat and a second read.
        var versioned = changes == null || await Versioned(changes, cancellationToken);
        await Read();
        if (!versioned)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(WriterWait);
            try
            {
                while (!await Versioned(changes, wait.Token))
                    await Task.Delay(WriterCheckInterval, wait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation(
                    "Holder list start-up read ran on {ListedTicker} in {ElapsedMs} ms without its version statements: no holdings writer beat within {WaitSeconds} s",
                    ticker,
                    ElapsedMs(started),
                    WriterWait.TotalSeconds
                );
                return HolderListStartupOutcome.Ran;
            }
            await Read();
        }
        logger.LogInformation(
            "Holder list start-up read ran on {ListedTicker} in {ElapsedMs} ms",
            ticker,
            ElapsedMs(started)
        );
        return HolderListStartupOutcome.Ran;
    }

    // Whether a read now gets the change digests its version phase needs; keys do not decide it.
    private static async Task<bool> Versioned(
        HolderListChangeRepository changes,
        CancellationToken cancellationToken
    ) => await changes.GetDigests([], cancellationToken) != null;

    private static long ElapsedMs(long started) =>
        (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
