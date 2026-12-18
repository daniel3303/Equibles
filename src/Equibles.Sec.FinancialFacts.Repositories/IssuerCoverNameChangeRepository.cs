using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class IssuerCoverNameChangeRepository : BaseRepository<IssuerCoverNameChange>
{
    public IssuerCoverNameChangeRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<IssuerCoverNameChange> GetByIssuerId(Guid issuerId) =>
        GetAll().Where(row => row.EquityIssuerId == issuerId);

    /// <summary>One row per filing: a re-read of the same filing replaces its statement.</summary>
    public Task Upsert(IssuerCoverNameChange statement, CancellationToken cancellationToken) =>
        GetDbSet()
            .Upsert(statement)
            .On(row => row.DocumentId)
            .WhenMatched(
                (existing, incoming) =>
                    new IssuerCoverNameChange
                    {
                        EquityIssuerId = incoming.EquityIssuerId,
                        AccessionNumber = incoming.AccessionNumber,
                        Form = incoming.Form,
                        FiledDate = incoming.FiledDate,
                        EventDate = incoming.EventDate,
                        RegistrantName = incoming.RegistrantName,
                        FormerName = incoming.FormerName,
                    }
            )
            .RunAsync(cancellationToken);

    public Task<int> DeleteByDocumentId(Guid documentId, CancellationToken cancellationToken) =>
        GetDbSet().Where(row => row.DocumentId == documentId).ExecuteDeleteAsync(cancellationToken);
}
