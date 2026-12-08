using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class HolderListChangeRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<HolderListChange>(dbContext)
{
    /// <summary>
    /// Each key's digest, or null when the database keeps no change log (a schema built without
    /// the migration, or a non-Postgres provider), since a digest no trigger moves proves nothing.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, long>> GetDigests(
        IReadOnlyCollection<string> keys,
        CancellationToken cancellationToken = default
    )
    {
        if (!DbContext.Database.IsNpgsql())
            return null;
        var wanted = keys.Distinct(StringComparer.Ordinal).ToArray();
        var triggerPattern = HolderListChangeKeys.TriggerPrefix + "%";
        // One round trip: the keys' sums and the installed trigger count, which stands in the
        // result under an empty key no real key uses.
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
                WHERE t.tgname LIKE {1} AND NOT t.tgisinternal
                """,
                wanted,
                triggerPattern
            )
            .ToListAsync(cancellationToken);
        var installed = rows.Where(row => row.Key == "").Sum(row => row.Weight);
        if (installed < HolderListChangeKeys.TriggerCount)
            return null;
        var digests = rows.Where(row => row.Key != "")
            .ToDictionary(row => row.Key, row => row.Weight, StringComparer.Ordinal);
        foreach (var key in wanted)
            digests.TryAdd(key, 0);
        return digests;
    }

    /// <summary>
    /// Folds each key's rows into one carrying their summed weight. One statement deletes the rows
    /// its snapshot sees and inserts their sum, so every reader sees the same digest before and
    /// after, and rows appended meanwhile stay as they are.
    /// </summary>
    public Task<int> Compact(CancellationToken cancellationToken = default) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            WITH folded AS (
                DELETE FROM "HolderListChange" AS c
                WHERE c."Key" IN (
                    SELECT "Key" FROM "HolderListChange" GROUP BY "Key" HAVING count(*) > 1
                )
                RETURNING c."Key", c."Weight"
            )
            INSERT INTO "HolderListChange" ("Key", "Weight")
            SELECT "Key", sum("Weight") FROM folded GROUP BY "Key"
            """,
            cancellationToken
        );
}
