using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class FinancialConceptAnchorRepository : BaseRepository<FinancialConceptAnchor>
{
    public FinancialConceptAnchorRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FinancialConceptAnchor> GetByDocumentId(Guid documentId) =>
        GetAll().Where(anchor => anchor.DocumentId == documentId);
}
