using System.Data;
using System.Text.RegularExpressions;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Equibles.Holdings.Repositories;

public partial class HolderListChangeRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<HolderListChange>(dbContext)
{
    // What pg_export_snapshot() returns; SET TRANSACTION SNAPSHOT takes only a literal.
    [GeneratedRegex("^[0-9A-F]{1,16}-[0-9A-F]{1,16}-[0-9]{1,10}$")]
    private static partial Regex SnapshotIdPattern();

    // LIKE reads an unescaped underscore as any one character.
    private static readonly string TriggerPattern =
        HolderListChangeKeys.TriggerPrefix.Replace("_", "\\_") + "%";

    // Distinct from the legacy HolderListChange_ prefix so older binaries counting TriggerCount
    // still see exactly 20 triggers. Requiring ALWAYS and encoding each trigger's OID and extended
    // xmin ensures disabling, dropping, downgrading or re-enabling invalidates stale quarter memos.
    internal const string QuarterFilersTriggerGeneration = """
        (
            SELECT CASE WHEN count(*) = 4 AND bool_and(t.tgenabled = 'A') THEN
                string_agg(t.oid::text || ':' || (
                    x.xmax - (x.xmax - t.xmin::text::bigint + 4294967296) % 4294967296
                )::text, '/' ORDER BY t.tgname)
            END
            FROM pg_trigger t
            CROSS JOIN (SELECT pg_snapshot_xmax(pg_current_snapshot())::text::bigint AS xmax) x
            WHERE t.tgrelid = to_regclass('"InstitutionalFiling"') AND NOT t.tgisinternal
                AND t.tgname IN ('QuarterFilersChange_InstitutionalFilingInsert',
                    'QuarterFilersChange_InstitutionalFilingUpdate',
                    'QuarterFilersChange_InstitutionalFilingDelete',
                    'QuarterFilersChange_InstitutionalFilingTruncate')
        )
        """;

    /// <summary>
    /// Each key's digest, or null when the digests vouch for nothing: a database without every
    /// trigger enabled (a schema built without the migration, a disabled trigger, a non-Postgres
    /// provider), or no heartbeat from the holdings worker within its lease, since an older worker
    /// commits a 13F rollup after its positions and a digest it leaves still would hide them.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, long>> GetDigests(
        IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string> laneTriggers = null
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
                UNION ALL
                SELECT 'trigger:' || t.tgname, 1::bigint
                FROM pg_trigger AS t
                WHERE t.tgname = ANY({4}) AND NOT t.tgisinternal AND t.tgenabled IN ('O', 'A')
                UNION ALL
                SELECT {5} || g.generation, 1::bigint
                FROM (SELECT
                """
                    + Stock13FQuarterSummaryRepository.PositionTriggerGeneration
                    + """
                         AS generation) g WHERE g.generation IS NOT NULL
                    UNION ALL
                    SELECT {6} || g.generation, 1::bigint
                    FROM (SELECT
                    """
                    + QuarterFilersTriggerGeneration
                    + """
                     AS generation) g WHERE g.generation IS NOT NULL
                    """,
                wanted,
                TriggerPattern,
                HolderListChangeKeys.Writer,
                (long)HolderListChangeKeys.WriterLeaseSeconds,
                laneTriggers?.Distinct(StringComparer.Ordinal).ToArray() ?? Array.Empty<string>(),
                HolderListChangeKeys.PositionTriggerGeneration,
                HolderListChangeKeys.QuarterFilersTriggerGeneration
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

    /// <summary>
    /// Names the snapshot of the transaction <see cref="ReadInOneSnapshot{T}"/> opened on this
    /// context, so other connections can read in it while that transaction stays open.
    /// </summary>
    public async Task<string> ExportSnapshot(CancellationToken cancellationToken = default)
    {
        var exported = await DbContext
            .Database.SqlQueryRaw<string>("SELECT pg_export_snapshot() AS \"Value\"")
            .ToListAsync(cancellationToken);
        return exported.Single();
    }

    /// <summary>
    /// Tries to rent a connection and import <paramref name="snapshotId"/> within the admission
    /// budget. A failure before admission returns false without starting <paramref name="read"/>.
    /// Once admitted, the read and its errors belong to the caller's transaction attempt.
    /// </summary>
    public async Task<bool> TryReadInImportedSnapshot(
        string snapshotId,
        Func<CancellationToken, Task> read,
        CancellationToken admissionToken,
        CancellationToken cancellationToken
    )
    {
        if (snapshotId == null || !SnapshotIdPattern().IsMatch(snapshotId))
            throw new ArgumentException("Not an exported snapshot id.", nameof(snapshotId));
        if (DbContext.Database.CurrentTransaction != null)
            throw new InvalidOperationException(
                "A snapshot is imported only by a new transaction."
            );
        var importSnapshot =
            "SET TRANSACTION SNAPSHOT '" + snapshotId + "'; SET TRANSACTION READ ONLY";
        var admitted = false;
        try
        {
            admissionToken.ThrowIfCancellationRequested();
            await using var transaction = await DbContext.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                admissionToken
            );
            // Import before the first query. A fork cannot retry on its own once its work starts.
            await DbContext.Database.ExecuteSqlRawAsync(importSnapshot, admissionToken);
            admissionToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            admitted = true;
            await read(cancellationToken);
            return true;
        }
        catch (Exception error)
            when (!admitted
                && error is (NpgsqlException or TimeoutException or OperationCanceledException)
            )
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }
}
