using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class CusipHandoverVerdictRepository : BaseRepository<CusipHandoverVerdict>
{
    public CusipHandoverVerdictRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<CusipHandoverVerdict> GetByIssuer(Guid issuerId) =>
        GetAll().Where(verdict => verdict.EquityIssuerId == issuerId);
}
