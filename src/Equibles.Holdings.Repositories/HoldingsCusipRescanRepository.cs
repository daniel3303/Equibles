using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class HoldingsCusipRescanRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<HoldingsCusipRescan>(dbContext)
{
    public Task<int> Enqueue(HoldingsCusipRescan request, CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "HoldingsCusipRescan"
                ("Id", "EquityIssuerId", "Ticker", "PreviousCusip", "Cusip", "ChangedCusips",
                    "RequestedAt")
            VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6})
            ON CONFLICT ("Id") DO NOTHING
            """,
            [
                request.Id,
                request.EquityIssuerId,
                request.Ticker,
                request.PreviousCusip,
                request.Cusip,
                request.ChangedCusips?.ToArray(),
                request.RequestedAt,
            ],
            cancellationToken
        );
}
