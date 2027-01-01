using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class HoldingsReplayBatchRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<HoldingsReplayBatch>(dbContext)
{
    /// <summary>The batch still converting, within its time limit.</summary>
    public IQueryable<HoldingsReplayBatch> GetOpen(DateTime now) =>
        GetAll()
            .Where(batch => batch.Phase == HoldingsReplayBatchPhase.Open && batch.ExpiresAt > now);

    /// <summary>The batches past their time limit whose expiry nobody has recorded.</summary>
    public IQueryable<HoldingsReplayBatch> GetOverdue(DateTime now) =>
        GetAll()
            .Where(batch => batch.Phase == HoldingsReplayBatchPhase.Open && batch.ExpiresAt <= now);

    /// <summary>
    /// The batches whose rescan requests, those made since they began, wait: one still open within
    /// its time limit, or a closed one until the worker takes its marker. Whoever asks whether a
    /// request is held asks it here, so the scan, the consumer and the coverage audit agree.
    /// </summary>
    internal static IQueryable<HoldingsReplayBatch> Holding(
        EquiblesFinancialDbContext dbContext,
        DateTime now
    )
    {
        var markers = dbContext
            .Set<ProcessedDataSet>()
            .Where(row => row.FileName == ProcessedDataSet.RescanPendingFileName);
        return dbContext
            .Set<HoldingsReplayBatch>()
            .Where(batch =>
                (batch.Phase == HoldingsReplayBatchPhase.Open && batch.ExpiresAt > now)
                || (batch.Phase == HoldingsReplayBatchPhase.Closed && markers.Any())
            );
    }

    /// <summary>
    /// Locks the batches that can hold a request to the end of the transaction: none is renewed or
    /// closed and no marker is taken meanwhile, and two callers weigh the held requests one after
    /// the other. Read the clock after it, since the wait can outlast a time limit.
    /// </summary>
    public Task LockUnfinished(CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT 1 FROM "HoldingsReplayBatch"
            WHERE "Phase" IN ({(int)HoldingsReplayBatchPhase.Open}, {(int)
                HoldingsReplayBatchPhase.Closed})
            FOR UPDATE
            """,
            cancellationToken
        );

    /// <summary>Lets one transaction at a time look for an earlier batch and add its own; readers go on.</summary>
    public Task LockForOpening(CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """LOCK TABLE "HoldingsReplayBatch" IN SHARE ROW EXCLUSIVE MODE""",
            cancellationToken
        );

    /// <summary>Writes the row at once, leaving what else the caller's context has staged unsaved.</summary>
    public Task Insert(HoldingsReplayBatch batch, CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "HoldingsReplayBatch"
                ("Id", "Cause", "Phase", "StartedAt", "ExpiresAt", "Issuers", "Numbers",
                    "FilingsOwed", "RequestsHeld")
            VALUES ({batch.Id}, {batch.Cause}, {(int)batch.Phase}, {batch.StartedAt},
                {batch.ExpiresAt}, {batch.Issuers}, {batch.Numbers}, {batch.FilingsOwed},
                {batch.RequestsHeld})
            """,
            cancellationToken
        );

    public Task<int> Close(Guid id, DateTime now, CancellationToken cancellationToken) =>
        GetOpen(now)
            .Where(batch => batch.Id == id)
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(batch => batch.Phase, HoldingsReplayBatchPhase.Closed)
                        .SetProperty(batch => batch.ClosedAt, now)
                        .SetProperty(
                            batch => batch.RequestsHeld,
                            batch =>
                                DbContext
                                    .Set<HoldingsCusipRescan>()
                                    .Count(row =>
                                        row.CompletedAt == null
                                        && row.RequestedAt >= batch.StartedAt
                                    )
                        ),
                cancellationToken
            );

    public Task<int> Expire(Guid id, DateTime now, CancellationToken cancellationToken) =>
        GetOverdue(now)
            .Where(batch => batch.Id == id)
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(batch => batch.Phase, HoldingsReplayBatchPhase.Expired)
                        .SetProperty(
                            batch => batch.RequestsHeld,
                            batch =>
                                DbContext
                                    .Set<HoldingsCusipRescan>()
                                    .Count(row =>
                                        row.CompletedAt == null
                                        && row.RequestedAt >= batch.StartedAt
                                    )
                        ),
                cancellationToken
            );

    /// <summary>Records on the closed batch that its marker was taken.</summary>
    public Task<int> StartReplay(DateTime now, CancellationToken cancellationToken) =>
        GetAll()
            .Where(batch => batch.Phase == HoldingsReplayBatchPhase.Closed)
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(batch => batch.Phase, HoldingsReplayBatchPhase.Replaying)
                        .SetProperty(batch => batch.ReplayStartedAt, now),
                cancellationToken
            );

    public Task<int> EndReplay(DateTime now, CancellationToken cancellationToken) =>
        GetAll()
            .Where(batch => batch.Phase == HoldingsReplayBatchPhase.Replaying)
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(batch => batch.Phase, HoldingsReplayBatchPhase.Replayed)
                        .SetProperty(batch => batch.ReplayEndedAt, now),
                cancellationToken
            );
}
