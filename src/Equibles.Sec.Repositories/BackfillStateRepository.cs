using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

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
    /// Keeps the earlier of the stored frontier and this one, adding the row when it is missing; safe
    /// against another process doing the same.
    /// </summary>
    public Task LowerFloor(string name, DateTime floor, CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "BackfillState" AS state ("Name", "Floor") VALUES ({name}, {floor})
            ON CONFLICT ("Name") DO UPDATE SET "Floor" = LEAST(state."Floor", EXCLUDED."Floor")
            """,
            cancellationToken
        );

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
