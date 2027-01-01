using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class LateCusipQuarterRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<LateCusipQuarter>(dbContext)
{
    /// <summary>Follows a row that was read untracked, so a save writes only what is set after this.</summary>
    public void Attach(LateCusipQuarter row) => DbContext.Attach(row);

    /// <summary>Whether a followed row now holds another value than the stored one.</summary>
    public bool IsChanged(LateCusipQuarter row) =>
        DbContext.Entry(row).State == EntityState.Modified;
}
