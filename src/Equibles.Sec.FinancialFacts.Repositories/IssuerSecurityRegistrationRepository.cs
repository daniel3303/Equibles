using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class IssuerSecurityRegistrationRepository : BaseRepository<IssuerSecurityRegistration>
{
    public IssuerSecurityRegistrationRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<IssuerSecurityRegistration> GetByIssuerId(Guid issuerId)
    {
        return GetAll().Where(s => s.EquityIssuerId == issuerId);
    }

    /// <summary>
    /// The rows titled just "Common" whose filing was read in full (<see cref="BareCommonTitle"/>). A reader
    /// that classifies stored titles asks this first and passes the answer to <c>StoredRegistrationTitle</c>.
    /// </summary>
    public IQueryable<IssuerSecurityRegistration> GetCommonTitlesReadInFull() =>
        BareCommonTitle.ReadInFull(GetAll(), DbContext.Set<Document>());
}
