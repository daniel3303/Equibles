using System.Data;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class HolderListChangeRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<HolderListChange>(dbContext)
{
    // LIKE reads an unescaped underscore as any one character.
    private static readonly string TriggerPattern =
        HolderListChangeKeys.TriggerPrefix.Replace("_", "\\_") + "%";

    /// <summary>
    /// Each key's digest, or null when the digests vouch for nothing: a database without every
    /// trigger enabled (a schema built without the migration, a disabled trigger, a non-Postgres
    /// provider), or no heartbeat from the holdings worker within its lease, since an older worker
    /// commits a 13F rollup after its positions and a digest it leaves still would hide them.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, long>> GetDigests(
        IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken = default
    )
    {
        if (!DbContext.Database.IsNpgsql())
            return null;
        var wanted = keys.Distinct(StringComparer.Ordinal).ToArray();
        // One round trip: the keys' sums, then two checks under keys no real key uses: the
        // triggers that fire in a normal session ('O' origin, 'A' always), and the live heartbeats.
        var rows = await DbContext
            .Database.SqlQueryRaw<HolderListChangeDigest>(
                """
                SELECT c."Key", sum(c."Weight")::bigint AS "Weight"
                FROM "HolderListChange" AS c
                WHERE c."Key" = ANY({0})
                GROUP BY c."Key"
                UNION ALL
                SELECT '', count(*)
                FROM pg_trigger AS t
                WHERE t.tgname LIKE {1} AND NOT t.tgisinternal AND t.tgenabled IN ('O', 'A')
                UNION ALL
                SELECT {2}, count(*)
                FROM "HolderListChange" AS c
                WHERE c."Key" = {2} AND c."Weight" >= extract(epoch FROM now())::bigint - {3}
                """,
                wanted,
                TriggerPattern,
                HolderListChangeKeys.Writer,
                (long)HolderListChangeKeys.WriterLeaseSeconds
            )
            .ToListAsync(cancellationToken);
        var installed = rows.Where(row => row.Key == "").Sum(row => row.Weight);
        var writing = rows.Where(row => row.Key == HolderListChangeKeys.Writer)
            .Sum(row => row.Weight);
        if (installed < HolderListChangeKeys.TriggerCount || writing == 0)
            return null;
        var digests = rows.Where(row => row.Key != "" && row.Key != HolderListChangeKeys.Writer)
            .ToDictionary(row => row.Key, row => row.Weight, StringComparer.Ordinal);
        foreach (var key in wanted)
            digests.TryAdd(key, 0);
        return digests;
    }

    /// <summary>
    /// Records that a holdings worker of this release is running, stamped with the database's
    /// clock so hosts with skewed clocks agree. The log has no trigger, so no digest moves.
    /// </summary>
    public Task<int> Heartbeat(CancellationToken cancellationToken = default) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            WITH beat AS (
                UPDATE "HolderListChange" SET "Weight" = extract(epoch FROM now())::bigint
                WHERE "Key" = {0}
                RETURNING 1
            )
            INSERT INTO "HolderListChange" ("Key", "Weight")
            SELECT {0}, extract(epoch FROM now())::bigint
            WHERE NOT EXISTS (SELECT 1 FROM beat)
            """,
            [HolderListChangeKeys.Writer],
            cancellationToken
        );

    /// <summary>Withdraws the heartbeat when the worker stops, so readers stop caching at once.</summary>
    public Task<int> RetireHeartbeat(CancellationToken cancellationToken = default) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """DELETE FROM "HolderListChange" WHERE "Key" = {0}""",
            [HolderListChangeKeys.Writer],
            cancellationToken
        );

    /// <summary>
    /// Folds each key's rows into one carrying their summed weight, and keeps only the newest
    /// heartbeat. One statement deletes the rows its snapshot sees and inserts their sum, so every
    /// reader sees the same digest before and after, and rows appended meanwhile stay as they are.
    /// </summary>
    public Task<int> Compact(CancellationToken cancellationToken = default) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            WITH folded AS (
                DELETE FROM "HolderListChange" AS c
                WHERE c."Key" IN (
                    SELECT "Key" FROM "HolderListChange"
                    WHERE "Key" <> {0}
                    GROUP BY "Key" HAVING count(*) > 1
                )
                RETURNING c."Key", c."Weight"
            ),
            superseded_beats AS (
                DELETE FROM "HolderListChange" AS c
                WHERE c."Key" = {0}
                    AND c."Weight" < (SELECT max("Weight") FROM "HolderListChange" WHERE "Key" = {0})
            )
            INSERT INTO "HolderListChange" ("Key", "Weight")
            SELECT "Key", sum("Weight") FROM folded GROUP BY "Key"
            """,
            [HolderListChangeKeys.Writer],
            cancellationToken
        );

    /// <summary>
    /// Runs <paramref name="read"/> in one REPEATABLE READ, READ ONLY transaction on this context,
    /// so every statement sees one snapshot; <c>true</c> tells it the snapshot is its own. Outside
    /// PostgreSQL, or inside a caller's transaction, it runs as it is and is told <c>false</c>.
    /// </summary>
    public async Task<T> ReadInOneSnapshot<T>(
        Func<bool, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken = default
    )
    {
        if (!DbContext.Database.IsNpgsql() || DbContext.Database.CurrentTransaction != null)
            return await read(false, cancellationToken);
        var strategy = DbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(
            async operationCancellationToken =>
            {
                await using var transaction = await DbContext.Database.BeginTransactionAsync(
                    IsolationLevel.RepeatableRead,
                    operationCancellationToken
                );
                await DbContext.Database.ExecuteSqlRawAsync(
                    "SET TRANSACTION READ ONLY",
                    operationCancellationToken
                );
                // Nothing was written, so the transaction ends when it is disposed.
                return await read(true, operationCancellationToken);
            },
            cancellationToken
        );
    }
}
