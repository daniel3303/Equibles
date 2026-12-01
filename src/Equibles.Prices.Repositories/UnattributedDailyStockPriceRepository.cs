using Equibles.Data;
using Equibles.Prices.Data.Models;

namespace Equibles.Prices.Repositories;

// Unresolved observations are explicit research history, never a substitute for listed prices.
public class UnattributedDailyStockPriceRepository : BaseRepository<UnattributedDailyStockPrice>
{
    public UnattributedDailyStockPriceRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<UnattributedDailyStockPrice> GetByIssuer(Guid issuerId) =>
        GetAll().Where(price => price.EquityIssuerId == issuerId);
}
