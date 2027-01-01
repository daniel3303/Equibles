using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories;

public class LateCusipSeriesRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<LateCusipSeries>(dbContext)
{
    /// <summary>Follows a row that was read untracked, so a save writes only what is set after this.</summary>
    public void Attach(LateCusipSeries row) => DbContext.Attach(row);

    /// <summary>Whether a followed row now holds another value than the stored one.</summary>
    public bool IsChanged(LateCusipSeries row) =>
        DbContext.Entry(row).State == EntityState.Modified;
}
