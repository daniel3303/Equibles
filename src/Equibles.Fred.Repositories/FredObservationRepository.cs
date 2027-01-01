using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Fred.Data.Models;

namespace Equibles.Fred.Repositories;

public class FredObservationRepository : BaseRepository<FredObservation>
{
    // The short frequency code of a daily series, whichever publisher states it.
    internal const string DailyFrequency = "D";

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
    public IQueryable<FredObservation> GetLatestPerSeries() =>
        GetPerSeries(DbContext.Set<FredSeries>(), newerObservations: 0);

    /// <summary>
    /// The observation immediately before the latest one of each series, the "previous" column of the
    /// latest-data snapshot. A series with a single observation has none.
    /// </summary>
    public IQueryable<FredObservation> GetPreviousPerSeries() =>
        GetPerSeries(DbContext.Set<FredSeries>(), newerObservations: 1);

    /// <summary>
    /// What a release calendar needs of the given series, in one query: each one's latest and previous observation and, for
    /// a daily level a scheduled release decides, the one in force on the release's most recent day and the first one after
    /// it. The same observation can come back more than once.
    /// </summary>
    public IQueryable<FredObservation> GetForReleaseValues(IReadOnlyCollection<Guid> seriesIds)
    {
        var requested = DbContext.Set<FredSeries>().Where(s => seriesIds.Contains(s.Id));
        return GetPerSeries(requested, newerObservations: 0)
            .Concat(GetPerSeries(requested, newerObservations: 1))
            .Concat(GetDecidedLevels(requested, afterTheDecision: false))
            .Concat(GetDecidedLevels(requested, afterTheDecision: true));
    }

    // The level in force on the day of each series' most recent decision, or the first one dated after it. Later levels are
    // not the decision's: a change between meetings would replace its value.
    private IQueryable<FredObservation> GetDecidedLevels(
        IQueryable<FredSeries> scope,
        bool afterTheDecision
    )
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var observations = GetAll();
        var decided =
            from series in scope
            where
                series.Frequency == DailyFrequency
                && series.FredRelease.Importance > FredReleaseImportance.Low
            select new
            {
                series.Id,
                Date = series
                    .FredRelease.ReleaseDates.Where(d => d.Date <= today)
                    .Max(d => (DateOnly?)d.Date),
            };
        return afterTheDecision
            ? from series in decided
            from observation in observations
            where
                observation.FredSeriesId == series.Id
                && observation.Date
                    == observations
                        .Where(o =>
                            o.FredSeriesId == series.Id
                            && o.Value != null
                            && o.Date > series.Date
                            && o.Date <= today
                        )
                        .OrderBy(o => o.Date)
                        .Select(o => (DateOnly?)o.Date)
                        .FirstOrDefault()
            select observation
            : from series in decided
            from observation in observations
            where
                observation.FredSeriesId == series.Id
                && observation.Date
                    == observations
                        .Where(o =>
                            o.FredSeriesId == series.Id && o.Value != null && o.Date <= series.Date
                        )
                        .OrderByDescending(o => o.Date)
                        .Select(o => (DateOnly?)o.Date)
                        .FirstOrDefault()
            select observation;
    }

    // Observed means a stated value dated today or earlier: a projection series (GDPPOT carries CBO
    // estimates to 2036) never offers a future quarter as its current value. The date is looked up
    // series by series, so each one costs a few entries of the unique (series, date) index; grouping
    // the observations instead sorts the whole table. A series without enough observations compares
    // its dates with NULL and returns no row.
    private IQueryable<FredObservation> GetPerSeries(
        IQueryable<FredSeries> scope,
        int newerObservations
    )
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var observations = GetAll();
        return from series in scope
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
