using Equibles.Data;
using Equibles.Fred.Data.Models;

namespace Equibles.Fred.Repositories;

public class FredReleaseDateRepository : BaseRepository<FredReleaseDate>
{
    internal FredForwardFigureRepository ForwardFigures { get; }

    public FredReleaseDateRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext)
    {
        ForwardFigures = new FredForwardFigureRepository(dbContext);
    }

    public IQueryable<FredReleaseDate> GetInRange(DateOnly startDate, DateOnly endDate)
    {
        return GetAll().Where(d => d.Date >= startDate && d.Date <= endDate);
    }

    // Each release's most recent date on or before the given one.
    public IQueryable<FredReleaseDate> GetMostRecent(
        IReadOnlyCollection<Guid> releaseIds,
        DateOnly asOf
    )
    {
        var dates = GetAll();
        return dates.Where(d =>
            releaseIds.Contains(d.FredReleaseId)
            && d.Date <= asOf
            && !dates.Any(later =>
                later.FredReleaseId == d.FredReleaseId && later.Date > d.Date && later.Date <= asOf
            )
        );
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
