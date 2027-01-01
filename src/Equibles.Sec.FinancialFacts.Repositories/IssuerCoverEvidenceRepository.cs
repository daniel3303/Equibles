using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class IssuerCoverEvidenceRepository : BaseRepository<IssuerCoverEvidence>
{
    public IssuerCoverEvidenceRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<IssuerCoverEvidence> GetByIssuerId(Guid issuerId) =>
        GetAll().Where(row => row.EquityIssuerId == issuerId);

    public IQueryable<IssuerCoverEvidence> GetByDocumentId(Guid documentId) =>
        GetAll().Where(row => row.DocumentId == documentId);
}
