using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class ReleaseStatedRevenueRepository : BaseRepository<ReleaseStatedRevenue>
{
    public ReleaseStatedRevenueRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<ReleaseStatedRevenue> GetByIssuerId(Guid issuerId) =>
        GetAll().Where(revenue => revenue.EquityIssuerId == issuerId);
}
