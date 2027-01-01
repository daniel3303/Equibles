using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.Repositories.Releases;

/// <summary>
/// The actual and previous values of calendar rows. A revision overwrites the stored value and no vintages are kept, so a
/// value is stated only on a row it is still true of: upcoming rows and each release's most recent one.
/// </summary>
public static class ReleaseValuesLoader
{
    // One import builds a series' observations in a single pass, so their first-stored times are moments apart.
    private static readonly TimeSpan ImportBatch = TimeSpan.FromMinutes(1);

    /// <summary>The status and values of every requested row, keyed by release and date.</summary>
    public static async Task<
        IReadOnlyDictionary<(Guid ReleaseId, DateOnly Date), ReleaseRowValues>
    > Load(
        FredSeriesRepository seriesRepository,
        FredObservationRepository observationRepository,
        FredReleaseDateRepository releaseDateRepository,
        IEnumerable<(Guid ReleaseId, DateOnly Date)> rows,
        CancellationToken cancellationToken = default
    )
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var requested = rows.Distinct().ToList();
        var releaseIds = requested.Select(row => row.ReleaseId).Distinct().ToList();
        if (releaseIds.Count == 0)
            return new Dictionary<(Guid, DateOnly), ReleaseRowValues>();

        var mostRecent = await releaseDateRepository
            .GetMostRecent(releaseIds, today)
            .Select(d => new ReleasedDate(d.FredReleaseId, d.Date, d.ReferencePeriod))
            .ToDictionaryAsync(d => d.ReleaseId, cancellationToken);
        bool StatesValues((Guid ReleaseId, DateOnly Date) row) =>
            row.Date > today || mostRecent.GetValueOrDefault(row.ReleaseId)?.Date == row.Date;

        var valued = requested.Where(StatesValues).Select(row => row.ReleaseId).Distinct().ToList();
        var series =
            valued.Count == 0
                ? []
                : await seriesRepository
                    .GetAll()
                    .Where(s =>
                        s.FredReleaseId != null
                        && valued.Contains(s.FredReleaseId.Value)
                        && !s.Discontinued
                    )
                    .OrderBy(s => s.SeriesId)
                    .Select(s => new ReleaseSeries(
                        s.Id,
                        s.FredReleaseId.Value,
                        s.SeriesId,
                        s.Title,
                        s.Units,
                        s.Frequency == FredObservationRepository.DailyFrequency
                            && s.FredRelease.Importance > FredReleaseImportance.Low
                    ))
                    .ToListAsync(cancellationToken);
        var observations =
            series.Count == 0
                ? []
                : (
                    await observationRepository
                        .GetForReleaseValues(series.Select(s => s.Id).ToList())
                        .AsNoTracking()
                        .ToListAsync(cancellationToken)
                )
                    .GroupBy(o => o.FredSeriesId)
                    .ToDictionary(
                        group => group.Key,
                        group =>
                            group.DistinctBy(o => o.Date).OrderByDescending(o => o.Date).ToList()
                    );
        var seriesByRelease = series.ToLookup(s => s.ReleaseId);

        return requested.ToDictionary(
            row => row,
            row =>
            {
                if (!StatesValues(row))
                    return new ReleaseRowValues(ReleaseValueStatus.Past, []);

                var updated = seriesByRelease[row.ReleaseId].ToList();
                var headline = ReleaseHeadlineSeries.Of(updated.Select(s => s.SeriesId).ToList());
                var upcoming = row.Date > today;
                var readings = updated
                    .Select(s =>
                        Read(
                            s,
                            observations.GetValueOrDefault(s.Id, []),
                            upcoming ? null : mostRecent[row.ReleaseId],
                            s.SeriesId == headline
                        )
                    )
                    .ToList();
                var status =
                    upcoming ? ReleaseValueStatus.Upcoming
                    : readings.Count == 0 || readings.Exists(r => r.Actual != null)
                        ? ReleaseValueStatus.Released
                    : ReleaseValueStatus.Pending;
                return new ReleaseRowValues(status, readings);
            }
        );
    }

    private static ReleaseReading Read(
        ReleaseSeries series,
        List<FredObservation> newestFirst,
        ReleasedDate released,
        bool isHeadline
    )
    {
        var (actual, previous) =
            released == null ? (null, newestFirst.FirstOrDefault())
            : series.IsDecidedLevel ? Decided(newestFirst, released.Date)
            : Printed(newestFirst, released);
        return new ReleaseReading(
            series.SeriesId,
            series.Title,
            series.Units,
            isHeadline,
            actual?.Date,
            actual?.Value,
            previous?.Date,
            previous?.Value
        );
    }

    // A decided rate takes effect the day after the decision, and its daily level repeats the old rate until then: the
    // decision's value is the first level dated after it, against the one in force on the day.
    private static (FredObservation Actual, FredObservation Previous) Decided(
        List<FredObservation> newestFirst,
        DateOnly decision
    ) => (newestFirst.FindLast(o => o.Date > decision), newestFirst.Find(o => o.Date <= decision));

    private static (FredObservation Actual, FredObservation Previous) Printed(
        List<FredObservation> newestFirst,
        ReleasedDate released
    )
    {
        var newest = newestFirst.FirstOrDefault();
        var before = newestFirst.ElementAtOrDefault(1);
        return newest != null && IsPrintOf(newest, before, released)
            ? (newest, before)
            : (null, newest);
    }

    // The period the schedule states decides where there is one. Otherwise the newest period must have been first stored on
    // or after the release date and on its own: a first or bulk import stores it together with the period before it, which
    // says nothing about when either was published.
    private static bool IsPrintOf(
        FredObservation newest,
        FredObservation before,
        ReleasedDate released
    ) =>
        string.IsNullOrWhiteSpace(released.ReferencePeriod)
            ? DateOnly.FromDateTime(newest.CreationTime) >= released.Date
                && before != null
                && newest.CreationTime - before.CreationTime > ImportBatch
            : newest.Date == StatedPeriod.FirstDay(released.ReferencePeriod);

    private sealed record ReleasedDate(Guid ReleaseId, DateOnly Date, string ReferencePeriod);

    private sealed record ReleaseSeries(
        Guid Id,
        Guid ReleaseId,
        string SeriesId,
        string Title,
        string Units,
        bool IsDecidedLevel
    );
}
