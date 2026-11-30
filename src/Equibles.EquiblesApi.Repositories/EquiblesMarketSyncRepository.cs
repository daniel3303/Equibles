using Equibles.Data;
using Equibles.EquiblesApi.Data.Models;

namespace Equibles.EquiblesApi.Repositories;

public class EquiblesMarketSyncRepository : BaseRepository<EquiblesMarketSync>
{
    public EquiblesMarketSyncRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }
}
