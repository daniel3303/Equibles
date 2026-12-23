using Equibles.Data;
using Equibles.GovernmentContracts.Data.Models;

namespace Equibles.GovernmentContracts.Repositories;

public class GovernmentSubcontractRepository : BaseRepository<GovernmentSubcontract>
{
    public GovernmentSubcontractRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<GovernmentSubcontract> GetByFiscalYear(int fiscalYear) =>
        GetAll().Where(pair => pair.FiscalYear == fiscalYear);

    /// <summary>The pairs a party sits on, as prime contractor or as subcontractor.</summary>
    public IQueryable<GovernmentSubcontract> GetByParties(IReadOnlyCollection<string> ueis) =>
        GetAll()
            .Where(pair => ueis.Contains(pair.PrimeUei) || ueis.Contains(pair.SubcontractorUei));

    /// <summary>
    /// The pairs with the listed company on one side whose newest report is on or after
    /// <paramref name="since"/>: its subcontractors where it is the prime contractor, and its
    /// prime contractors where it is the subcontractor. A pair with the company on both sides
    /// is two of its own units, not a relationship.
    /// </summary>
    public IQueryable<GovernmentSubcontract> GetByIssuer(Guid issuerId, DateOnly since) =>
        GetAll()
            .Where(pair =>
                pair.LastActionDate >= since
                && (
                    pair.PrimeEquityIssuerId == issuerId
                    || pair.SubcontractorEquityIssuerId == issuerId
                )
                && pair.PrimeEquityIssuerId != pair.SubcontractorEquityIssuerId
            );
}
