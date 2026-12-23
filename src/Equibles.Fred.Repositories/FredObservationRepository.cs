using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Fred.Data.Models;

namespace Equibles.Fred.Repositories;

public class FredObservationRepository : BaseRepository<FredObservation>
{
    public FredObservationRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FredObservation> GetBySeries(FredSeries series)
    {
        return GetAll().Where(o => o.FredSeriesId == series.Id);
    }

    public IQueryable<FredObservation> GetBySeries(
        FredSeries series,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        return GetAll()
            .Where(o => o.FredSeriesId == series.Id && o.Date >= startDate && o.Date <= endDate);
    }

    public IQueryable<DateOnly> GetLatestDate(FredSeries series)
    {
        return GetAll().Where(o => o.FredSeriesId == series.Id).LatestValue(o => o.Date);
    }

    public IQueryable<DateOnly> GetEarliestDate(FredSeries series)
    {
        return GetAll()
            .Where(o => o.FredSeriesId == series.Id)
            .Select(o => o.Date)
            .OrderBy(date => date)
            .Take(1);
    }

    /// <summary>The newest observation of each series.</summary>
    public IQueryable<FredObservation> GetLatestPerSeries() => GetPerSeries(newerObservations: 0);

    /// <summary>
    /// The observation immediately before the latest one of each series, the "previous" column of the
    /// latest-data snapshot. A series with a single observation has none.
    /// </summary>
    public IQueryable<FredObservation> GetPreviousPerSeries() => GetPerSeries(newerObservations: 1);

    // Observed means a stated value dated today or earlier: a projection series (GDPPOT carries CBO
    // estimates to 2036) never offers a future quarter as its current value. The date is looked up
    // series by series, so each one costs a few entries of the unique (series, date) index; grouping
    // the observations instead sorts the whole table. A series without enough observations compares
    // its dates with NULL and returns no row.
    private IQueryable<FredObservation> GetPerSeries(int newerObservations)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var observations = GetAll();
        return from series in DbContext.Set<FredSeries>()
            from observation in observations
            where
                observation.FredSeriesId == series.Id
                && observation.Date
                    == observations
                        .Where(o =>
                            o.FredSeriesId == series.Id && o.Value != null && o.Date <= today
                        )
                        .OrderByDescending(o => o.Date)
                        .Select(o => (DateOnly?)o.Date)
                        .Skip(newerObservations)
                        .FirstOrDefault()
            select observation;
    }
}
