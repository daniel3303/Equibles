using Equibles.Data;
using Equibles.Finra.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.Repositories;

public class FinraDailyListRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<FinraDailyListHead>(dbContext)
{
    public Task<FinraDailyListHead> Read(string scopeHash, CancellationToken cancellationToken) =>
        GetAll()
            .AsNoTracking()
            .Where(head => head.ScopeHash == scopeHash)
            .Include(head => head.Snapshot)
                .ThenInclude(snapshot => snapshot.Entries)
            .AsSingleQuery()
            .SingleOrDefaultAsync(cancellationToken);

    public Task<int> Invalidate(
        string scopeHash,
        long generation,
        DateTimeOffset evidenceAt,
        CancellationToken cancellationToken
    ) =>
        GetAll()
            .Where(head =>
                head.ScopeHash == scopeHash
                && head.Generation == generation
                && head.State == FinraDailyListState.Complete
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(head => head.Generation, head => head.Generation + 1)
                        .SetProperty(head => head.State, FinraDailyListState.Disputed)
                        .SetProperty(head => head.VerifiedThrough, (DateOnly?)null)
                        .SetProperty(head => head.UpdatedAt, evidenceAt),
                cancellationToken
            );

    public Task<int> TryRestore(
        string scopeHash,
        long generation,
        FinraDailyListSnapshot snapshot,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken
    ) =>
        GetAll()
            .Where(head =>
                head.ScopeHash == scopeHash
                && head.Generation == generation
                && head.SnapshotId == snapshot.Id
                && head.State == FinraDailyListState.Disputed
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(head => head.Generation, head => head.Generation + 1)
                        .SetProperty(head => head.State, snapshot.State)
                        .SetProperty(head => head.VerifiedThrough, snapshot.ThroughDate)
                        .SetProperty(head => head.UpdatedAt, updatedAt),
                cancellationToken
            );

    public async Task<bool> TryPublish(
        long expectedGeneration,
        FinraDailyListSnapshot snapshot,
        DateOnly? verifiedThrough,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await DbContext.Database.BeginTransactionAsync(
            cancellationToken
        );
        // All writers serialize at the head, including simultaneous first captures.
        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "FinraDailyListHead" ("ScopeHash", "Generation", "State", "UpdatedAt")
            VALUES ({snapshot.ScopeHash}, 0, {(int)
                FinraDailyListState.Disputed}, {snapshot.RetrievedAt})
            ON CONFLICT ("ScopeHash") DO NOTHING
            """,
            cancellationToken
        );
        var head = (
            await GetDbSet()
                .FromSqlInterpolated(
                    $"""SELECT * FROM "FinraDailyListHead" WHERE "ScopeHash" = {snapshot.ScopeHash} FOR UPDATE"""
                )
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        ).Single();

        if (head.Generation != expectedGeneration)
            return false;

        DbContext.Set<FinraDailyListSnapshot>().Add(snapshot);
        try
        {
            await DbContext.SaveChangesAsync(cancellationToken);
            var changed = await GetAll()
                .Where(row =>
                    row.ScopeHash == head.ScopeHash && row.Generation == expectedGeneration
                )
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(row => row.SnapshotId, snapshot.Id)
                            .SetProperty(row => row.Generation, expectedGeneration + 1)
                            .SetProperty(row => row.State, snapshot.State)
                            .SetProperty(row => row.VerifiedThrough, verifiedThrough)
                            .SetProperty(row => row.UpdatedAt, snapshot.RetrievedAt),
                    cancellationToken
                );
            if (changed != 1)
                return false;

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        finally
        {
            // The import scope may retry; a rolled-back capture must not remain tracked.
            foreach (var entry in snapshot.Entries)
                DbContext.Entry(entry).State = EntityState.Detached;
            DbContext.Entry(snapshot).State = EntityState.Detached;
        }
    }
}
