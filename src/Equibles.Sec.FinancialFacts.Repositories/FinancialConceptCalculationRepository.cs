using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class FinancialConceptCalculationRepository : BaseRepository<FinancialConceptCalculation>
{
    public FinancialConceptCalculationRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FinancialConceptCalculation> GetByDocumentId(Guid documentId) =>
        GetAll().Where(calculation => calculation.DocumentId == documentId);
}
