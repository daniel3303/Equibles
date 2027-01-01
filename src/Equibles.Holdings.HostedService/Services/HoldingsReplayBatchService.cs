using System.Data;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Holds the rescan requests of a batch of CUSIP conversions and follows it with one replay of all
/// archives, which costs the same whatever the number of issuers.
/// </summary>
public class HoldingsReplayBatchService(
    HoldingsReplayBatchRepository batches,
    ProcessedDataSetRepository processed,
    HoldingsRescanSignal signal,
    ILogger<HoldingsReplayBatchService> logger
) : ICusipConversionBatches
{
    /// <summary>One batch, and so one replay, in this time, counted from the start of the last batch.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromDays(30);

    /// <summary>However often it is renewed, a batch holds no request for longer than this.</summary>
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromDays(7);

    public async Task<CusipConversionBatch> GetOpen(CancellationToken cancellationToken) =>
        Describe(
            await batches
                .GetOpen(DateTime.UtcNow)
                .AsNoTracking()
                .SingleOrDefaultAsync(cancellationToken)
        );

    public async Task<CusipConversionBatch> Open(
        string cause,
        TimeSpan timeLimit,
        CusipConversionBatchCounts counts,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cause);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeLimit, TimeSpan.Zero);
        if (!batches.HasActiveTransaction())
            throw new InvalidOperationException(
                "A replay batch opens in the transaction of its first conversion."
            );
        await batches.LockForOpening(cancellationToken);
        var now = DateTime.UtcNow;
        // An expired batch counts too: a batch that keeps dying would otherwise hold every rescan
        // for one time limit after another. So after one expiry the rest of a conversion goes
        // through the queue until the thirty days are over.
        var since = now - Cooldown;
        if (await batches.GetAll().AnyAsync(batch => batch.StartedAt > since, cancellationToken))
            return null;
        var opened = new HoldingsReplayBatch
        {
            Cause = cause,
            Phase = HoldingsReplayBatchPhase.Open,
            StartedAt = now,
            ExpiresAt = Limit(now, now, timeLimit),
            Issuers = counts.Issuers,
            Numbers = counts.Numbers,
            FilingsOwed = counts.FilingsOwed,
        };
        await batches.Insert(opened, cancellationToken);
        return Describe(opened);
    }

    public async Task<bool> Renew(
        Guid batchId,
        TimeSpan timeLimit,
        CusipConversionBatchCounts counts,
        CancellationToken cancellationToken
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeLimit, TimeSpan.Zero);
        await using var transaction = await batches.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        // The clock is read under the lock: the wait for a consumer can outlast the time limit, and
        // a batch whose requests a scan has already released must stay expired.
        await batches.LockUnfinished(cancellationToken);
        var now = DateTime.UtcNow;
        var open = batches.GetOpen(now).Where(batch => batch.Id == batchId);
        if (
            await open.Select(batch => (DateTime?)batch.StartedAt)
                .SingleOrDefaultAsync(cancellationToken)
            is not { } startedAt
        )
            return false;
        var expiresAt = Limit(startedAt, now, timeLimit);
        await open.ExecuteUpdateAsync(
            set =>
                set.SetProperty(batch => batch.ExpiresAt, expiresAt)
                    .SetProperty(batch => batch.Issuers, counts.Issuers)
                    .SetProperty(batch => batch.Numbers, counts.Numbers)
                    .SetProperty(batch => batch.FilingsOwed, counts.FilingsOwed),
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> Close(Guid batchId, CancellationToken cancellationToken)
    {
        await using (
            var transaction = await batches.CreateTransaction(
                IsolationLevel.ReadCommitted,
                cancellationToken
            )
        )
        {
            // Locked first, so the count sees a request whose event was being consumed.
            await batches.LockUnfinished(cancellationToken);
            if (await batches.Close(batchId, DateTime.UtcNow, cancellationToken) == 0)
                return false;
            await processed.QueueFullReplay(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        signal.RequestRescan();
        logger.LogInformation(
            "Replay batch {BatchId} closed; every archive is imported again",
            batchId
        );
        return true;
    }

    private static DateTime Limit(DateTime startedAt, DateTime now, TimeSpan timeLimit)
    {
        var cap = startedAt + MaximumDuration;
        return cap - now < timeLimit ? cap : now + timeLimit;
    }

    private static CusipConversionBatch Describe(HoldingsReplayBatch batch) =>
        batch == null
            ? null
            : new CusipConversionBatch(
                batch.Id,
                batch.Cause,
                batch.StartedAt,
                batch.ExpiresAt,
                new CusipConversionBatchCounts(batch.Issuers, batch.Numbers, batch.FilingsOwed)
            );
}
