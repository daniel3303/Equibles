using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class FinancialConceptCalculationRepository : BaseRepository<FinancialConceptCalculation>
{
    public FinancialConceptCalculationRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FinancialConceptCalculation> GetByDocumentId(Guid documentId) =>
        GetAll().Where(calculation => calculation.DocumentId == documentId);

    /// <summary>
    /// The arcs in the reports of <paramref name="issuerIds"/>. Arcs exist only for the types their one writer
    /// selects (<see cref="DocumentType.Esef"/>); naming them keeps a company that files none from having each of its
    /// documents probed.
    /// </summary>
    public IQueryable<FinancialConceptCalculation> GetByIssuerIds(
        IReadOnlyCollection<Guid> issuerIds
    ) =>
        GetAll()
            .Where(calculation =>
                issuerIds.Contains(calculation.Document.EquityIssuerId)
                && DocumentType.Esef.Contains(calculation.Document.DocumentType)
            );
}
