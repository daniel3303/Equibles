using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class SecArchiveDocumentRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<SecArchiveDocument>(dbContext)
{
    public async Task<SecArchiveDocument> ClaimPending(Guid documentId, CancellationToken token)
    {
        var rows = await GetDbSet()
            .FromSqlInterpolated(
                $"""
                 SELECT *
                 FROM "SecArchiveDocument"
                 WHERE "DocumentId" = {documentId} AND "SentAt" IS NULL
                 FOR UPDATE SKIP LOCKED
                 """
            )
            .ToListAsync(token);
        return rows.SingleOrDefault();
    }

    public Task SaveChanges(CancellationToken token) => DbContext.SaveChangesAsync(token);
}
