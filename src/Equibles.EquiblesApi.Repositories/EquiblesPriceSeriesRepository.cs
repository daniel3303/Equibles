using Equibles.Data;
using Equibles.EquiblesApi.Data.Models;

namespace Equibles.EquiblesApi.Repositories;

public class EquiblesPriceSeriesRepository : BaseRepository<EquiblesPriceSeries>
{
    public EquiblesPriceSeriesRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<EquiblesPriceSeries> GetByListings(IReadOnlyCollection<Guid> listingIds) =>
        GetAll().Where(series => listingIds.Contains(series.EquityListingId));
}
