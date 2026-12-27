using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class RestatedRevenueCheckRepository : BaseRepository<RestatedRevenueCheck>
{
    public RestatedRevenueCheckRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }
}
