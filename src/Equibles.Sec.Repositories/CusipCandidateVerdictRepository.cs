using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class CusipCandidateVerdictRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipCandidateVerdict>(dbContext)
{
    /// <summary>Whether saving would write the tracked row.</summary>
    public bool HasChanges(CusipCandidateVerdict verdict) =>
        DbContext.Entry(verdict).State != EntityState.Unchanged;
}
