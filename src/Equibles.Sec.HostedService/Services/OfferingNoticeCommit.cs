using Equibles.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Equibles.Sec.HostedService.Services;

internal static class OfferingNoticeCommit
{
    /// <summary>
    /// Saves the staged notices; false, with the staged rows dropped, when the issuer feed stored
    /// one of the same accessions first. The day is read again and that accession is then known.
    /// </summary>
    public static async Task<bool> TrySave(
        EquiblesFinancialDbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex)
            when (ex.InnerException
                    is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
            )
        {
            dbContext.ChangeTracker.Clear();
            return false;
        }
    }
}
