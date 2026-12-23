using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class ReleaseStatedQuarterRepository : BaseRepository<ReleaseStatedQuarter>
{
    public ReleaseStatedQuarterRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<ReleaseStatedQuarter> GetByIssuerId(Guid issuerId) =>
        GetAll().Where(quarter => quarter.EquityIssuerId == issuerId);

    public IQueryable<ReleaseStatedQuarter> GetByIssuerIds(IReadOnlyCollection<Guid> issuerIds) =>
        GetAll().Where(quarter => issuerIds.Contains(quarter.EquityIssuerId));
}
