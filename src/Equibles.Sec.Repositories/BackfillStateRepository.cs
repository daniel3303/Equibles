using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.Sec.Repositories;

public class BackfillStateRepository : BaseRepository<BackfillState>
{
    public BackfillStateRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public virtual async Task<BackfillState> GetByName(string name)
    {
        return await GetAll().FirstOrDefaultAsync(s => s.Name == name);
    }

    /// <summary>Adds the row when it is missing; safe against another process doing the same.</summary>
    public Task EnsureExists(string name, CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO "BackfillState" ("Name") VALUES ({name}) ON CONFLICT ("Name") DO NOTHING""",
            cancellationToken
        );

    /// <summary>
    /// A transaction on the financial context, for a frontier that must move together with the rows
    /// that ask for it.
    /// </summary>
    public Task<IDbContextTransaction> BeginTransaction(CancellationToken cancellationToken) =>
        DbContext.Database.BeginTransactionAsync(cancellationToken);

    public Task LowerFloor(string name, DateTime floor, CancellationToken cancellationToken) =>
        LowerFloors(new Dictionary<string, DateTime> { [name] = floor }, cancellationToken);

    /// <summary>
    /// Keeps the earlier of each stored frontier and the one given, adding the rows that are missing;
    /// safe against another process doing the same. Written in name order, so two writers of several
    /// rows never wait for each other.
    /// </summary>
    public Task LowerFloors(
        IReadOnlyDictionary<string, DateTime> floors,
        CancellationToken cancellationToken
    )
    {
        if (floors.Count == 0)
            return Task.CompletedTask;
        var names = floors.Keys.ToArray();
        var values = floors.Values.ToArray();
        return DbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "BackfillState" AS state ("Name", "Floor")
            SELECT given.name, given.floor
            FROM unnest({0}::text[], {1}::timestamptz[]) AS given(name, floor)
            ORDER BY given.name COLLATE "C"
            ON CONFLICT ("Name") DO UPDATE SET "Floor" = LEAST(state."Floor", EXCLUDED."Floor")
            """,
            [names, values],
            cancellationToken
        );
    }

    /// <summary>
    /// Removes the rows whose frontier is still the one the caller loaded, and names them. A row
    /// lowered since asks for more than the caller knows, so it stays.
    /// </summary>
    public Task<List<string>> TakeUnchanged(
        IReadOnlyCollection<BackfillState> loaded,
        CancellationToken cancellationToken
    )
    {
        var names = loaded.Select(state => state.Name).ToArray();
        var floors = loaded.Select(state => state.Floor).ToArray();
        return DbContext
            .Database.SqlQueryRaw<string>(
                """
                WITH unchanged AS (
                    SELECT state."Name" FROM "BackfillState" AS state
                    JOIN unnest({0}::text[], {1}::timestamptz[]) AS given(name, floor)
                      ON given.name = state."Name" AND given.floor IS NOT DISTINCT FROM state."Floor"
                    ORDER BY state."Name" COLLATE "C"
                    FOR UPDATE OF state
                )
                DELETE FROM "BackfillState" AS state USING unchanged
                WHERE state."Name" = unchanged."Name"
                RETURNING state."Name" AS "Value"
                """,
                names,
                floors
            )
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Sends a sweep back to the frontier, null for the beginning, unless it is there or earlier
    /// already, and marks the row with a new token either way. A sweep that loaded the same frontier
    /// before may have passed the file now owed, and <see cref="Advance"/> tells it by the token.
    /// </summary>
    public Task Restart(string name, DateTime? floor, CancellationToken cancellationToken)
    {
        var token = Guid.NewGuid();
        // LEAST passes over a null, which here is the earliest frontier of all.
        return DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "BackfillState" AS state ("Name", "RunToken") VALUES ({name}, {token})
            ON CONFLICT ("Name") DO UPDATE SET
                "RunToken" = EXCLUDED."RunToken",
                "Floor" = CASE
                    WHEN state."Floor" IS NULL OR {floor}::timestamptz IS NULL THEN NULL
                    ELSE LEAST(state."Floor", {floor}::timestamptz) END
            """,
            cancellationToken
        );
    }

    /// <summary>
    /// Moves a sweep from the frontier the caller loaded, or null when it had no row, to the next.
    /// False, with nothing written, when the frontier or its token has changed since.
    /// </summary>
    public async Task<bool> Advance(
        string name,
        BackfillState loaded,
        DateTime floor,
        CancellationToken cancellationToken
    ) =>
        await (
            loaded == null
                ? DbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO "BackfillState" ("Name", "Floor") VALUES ({name}, {floor})
                    ON CONFLICT ("Name") DO NOTHING
                    """,
                    cancellationToken
                )
                : DbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE "BackfillState" SET "Floor" = {floor}
                    WHERE "Name" = {name} AND "Floor" IS NOT DISTINCT FROM {loaded.Floor}::timestamptz
                      AND "RunToken" IS NOT DISTINCT FROM {loaded.RunToken}::uuid
                    """,
                    cancellationToken
                )
        ) == 1;

    /// <summary>
    /// Stores a worker's round over the one the caller loaded. False, with nothing written, when
    /// another run has taken the row since.
    /// </summary>
    public async Task<bool> ReplaceRound(
        BackfillState round,
        Guid? loadedRoundId,
        Guid? loadedRunToken,
        CancellationToken cancellationToken
    )
    {
        var replaced = await GetAll()
            .Where(row =>
                row.Name == round.Name
                && row.RoundId == loadedRoundId
                && row.RunToken == loadedRunToken
            )
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(row => row.RoundId, round.RoundId)
                        .SetProperty(row => row.RunToken, round.RunToken)
                        .SetProperty(row => row.StartedAt, round.StartedAt)
                        .SetProperty(row => row.FinishedAt, round.FinishedAt)
                        .SetProperty(row => row.Step, round.Step)
                        .SetProperty(row => row.Failures, round.Failures)
                        .SetProperty(row => row.RetryAt, round.RetryAt)
                        .SetProperty(row => row.Places, round.Places)
                        .SetProperty(row => row.Finished, round.Finished)
                        .SetProperty(row => row.Unfinished, round.Unfinished),
                cancellationToken
            );
        return replaced == 1;
    }
}
