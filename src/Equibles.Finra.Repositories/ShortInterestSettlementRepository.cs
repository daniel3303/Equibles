using Equibles.Data;
using Equibles.Finra.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.Repositories;

public class ShortInterestSettlementRepository : BaseRepository<ShortInterestSettlement>
{
    public ShortInterestSettlementRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>Adds the dates not recorded yet, inside the caller's transaction when there is one.</summary>
    public Task Record(IReadOnlyCollection<DateOnly> dates, CancellationToken cancellationToken)
    {
        if (dates.Count == 0)
            return Task.CompletedTask;
        var values = dates.Distinct().Order().ToArray();
        return DbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "ShortInterestSettlement" ("SettlementDate")
            SELECT given.date FROM unnest({0}::date[]) AS given(date) ORDER BY given.date
            ON CONFLICT ("SettlementDate") DO NOTHING
            """,
            [values],
            cancellationToken
        );
    }
}
