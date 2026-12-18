using Equibles.Data;
using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.Repositories;

/// <summary>Read access to stored Schedule 13D/13G cover-page filing details.</summary>
public class BeneficialOwnershipFilingDetailRepository : BaseRepository<BeneficialOwnershipFiling>
{
    public BeneficialOwnershipFilingDetailRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<BeneficialOwnershipFiling> GetIssuerSuppliedShareCounts(
        IReadOnlyCollection<string> canonicalIssuerCiks
    ) =>
        GetAll()
            .Where(filing =>
                !filing.IsUnreadable
                && filing.IssuerCik != null
                && canonicalIssuerCiks.Contains(filing.IssuerCik)
                && filing.IssuerSuppliedSharesOutstanding != null
                && filing.IssuerSuppliedSharesOutstanding > 0
                && filing.IssuerSuppliedSharesOutstandingAsOf != null
            );
}
