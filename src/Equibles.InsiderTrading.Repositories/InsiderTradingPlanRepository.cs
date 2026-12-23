using Equibles.Data;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories;

public class InsiderTradingPlanRepository : BaseRepository<InsiderTradingPlan>
{
    public InsiderTradingPlanRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<InsiderTradingPlan> GetByIssuerId(Guid issuer)
    {
        return GetAll().Where(p => p.EquityIssuerId == issuer);
    }

    public IQueryable<InsiderTradingPlan> GetByIssuerPeriod(Guid issuer, DateOnly periodEnd)
    {
        return GetAll().Where(p => p.EquityIssuerId == issuer && p.PeriodEnd == periodEnd);
    }
}
