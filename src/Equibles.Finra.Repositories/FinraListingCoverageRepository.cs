using Equibles.Data;
using Equibles.Finra.Data.Models;

namespace Equibles.Finra.Repositories;

public class FinraListingCoverageRepository : BaseRepository<FinraListingCoverage>
{
    public FinraListingCoverageRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FinraListingCoverage> GetByDataset(string dataset)
    {
        return GetAll().Where(row => row.Dataset == dataset);
    }

    public IQueryable<FinraListingCoverage> GetOwed(string dataset)
    {
        return GetAll()
            .Where(row =>
                row.Dataset == dataset
                && row.AbsentSince == null
                && row.OwedFrom != null
                && row.OwedThrough != null
            );
    }

    public IQueryable<FinraListingCoverage> GetRow(
        string dataset,
        Guid equityListingId,
        string sourceTicker
    )
    {
        return GetAll()
            .Where(row =>
                row.Dataset == dataset
                && row.EquityListingId == equityListingId
                && row.SourceTicker == sourceTicker
            );
    }

    public IQueryable<Guid> GetUnresolvedListingIds(string dataset)
    {
        return GetOwed(dataset).Select(row => row.EquityListingId).Distinct();
    }

    public IQueryable<Guid> GetAllUnresolvedListingIds()
    {
        return GetAll()
            .Where(row =>
                row.AbsentSince == null && row.OwedFrom != null && row.OwedThrough != null
            )
            .Select(row => row.EquityListingId)
            .Distinct();
    }
}
