using Equibles.Data;
using Equibles.DelayedTrades.Data.Models;

namespace Equibles.DelayedTrades.Repositories;

public class DelayedTradePendingVolumeRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<DelayedTradePendingVolume>(dbContext)
{
    public IQueryable<DelayedTradePendingVolume> GetByMarket(string marketCode) =>
        GetAll().Where(row => row.MarketCode == marketCode);
}
