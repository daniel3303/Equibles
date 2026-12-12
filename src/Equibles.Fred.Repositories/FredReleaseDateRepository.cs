using Equibles.Data;
using Equibles.Fred.Data.Models;

namespace Equibles.Fred.Repositories;

public class FredReleaseDateRepository : BaseRepository<FredReleaseDate>
{
    public FredReleaseDateRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FredReleaseDate> GetInRange(DateOnly startDate, DateOnly endDate)
    {
        return GetAll().Where(d => d.Date >= startDate && d.Date <= endDate);
    }

    // The days in the range on which a FRED release of the given importance or above is scheduled.
    public IQueryable<DateOnly> GetFredReleaseDays(
        DateOnly startDate,
        DateOnly endDate,
        FredReleaseImportance minimumImportance
    )
    {
        return GetInRange(startDate, endDate)
            .Where(d =>
                d.FredRelease.Source == IndicatorSource.Fred
                && d.FredRelease.Importance >= minimumImportance
            )
            .Select(d => d.Date)
            .Distinct();
    }
}
