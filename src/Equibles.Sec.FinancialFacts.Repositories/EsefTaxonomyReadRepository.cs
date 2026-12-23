using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class EsefTaxonomyReadRepository : BaseRepository<EsefTaxonomyRead>
{
    public EsefTaxonomyReadRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }
}
