using Equibles.CommonStocks.Data.Models;
using Equibles.Data;

namespace Equibles.CommonStocks.Repositories;

public class EquityListingFormerSymbolRepository : BaseRepository<EquityListingFormerSymbol>
{
    public EquityListingFormerSymbolRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<EquityListingFormerSymbol> GetBySource(string evidenceSource) =>
        GetAll().Where(former => former.EvidenceSource == evidenceSource);
}
