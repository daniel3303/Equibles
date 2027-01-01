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
    /// <summary>
    /// The values of each row, keyed by release and date. A release that updates no series still published has no entry.
    /// </summary>
    public static async Task<
        IReadOnlyDictionary<(Guid ReleaseId, DateOnly Date), ReleaseRowValues>
    > Load(
        FredSeriesRepository seriesRepository,
        FredObservationRepository observationRepository,
        IEnumerable<(Guid ReleaseId, DateOnly Date)> rows,
        CancellationToken cancellationToken = default
    )
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var requested = rows.Distinct().ToList();
        var releaseIds = requested.Select(row => row.ReleaseId).Distinct().ToList();
        if (releaseIds.Count == 0)
            return new Dictionary<(Guid, DateOnly), ReleaseRowValues>();

        var seriesByRelease = (
            await seriesRepository
                .GetAll()
                .Where(s =>
                    s.FredReleaseId != null
                    && releaseIds.Contains(s.FredReleaseId.Value)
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
                        && s.FredRelease.Importance > FredReleaseImportance.Low,
                    s.FredRelease.ReleaseDates.Where(d => d.Date <= today)
                        .Max(d => (DateOnly?)d.Date)
                ))
                .ToListAsync(cancellationToken)
        )
            .GroupBy(s => s.ReleaseId)
            .ToDictionary(group => group.Key, group => group.ToList());

        bool StatesValues((Guid ReleaseId, DateOnly Date) row) =>
            seriesByRelease.TryGetValue(row.ReleaseId, out var series)
            && (row.Date > today || row.Date == series[0].LastReleased);

        var readIds = requested
            .Where(StatesValues)
            .SelectMany(row => seriesByRelease[row.ReleaseId])
            .Select(s => s.Id)
            .Distinct()
            .ToList();
        var observations =
            readIds.Count == 0
                ? []
                : (
                    await observationRepository
                        .GetForReleaseValues(readIds)
                        .AsNoTracking()
                        .ToListAsync(cancellationToken)
                )
                    .GroupBy(o => o.FredSeriesId)
                    .ToDictionary(
                        group => group.Key,
                        group =>
                            group.DistinctBy(o => o.Date).OrderByDescending(o => o.Date).ToList()
                    );

        return requested
            .Where(row => seriesByRelease.ContainsKey(row.ReleaseId))
            .ToDictionary(
                row => row,
                row =>
                {
                    if (!StatesValues(row))
                        return new ReleaseRowValues(ReleaseValueStatus.Past, []);

                    var series = seriesByRelease[row.ReleaseId];
                    var headline = ReleaseHeadlineSeries.Of(
                        series.Select(s => s.SeriesId).ToList()
                    );
                    var upcoming = row.Date > today;
                    var readings = series
                        .Select(s =>
                            Read(
                                s,
                                observations.GetValueOrDefault(s.Id, []),
                                upcoming ? null : row.Date,
                                s.SeriesId == headline
                            )
                        )
                        .ToList();
                    var status =
                        upcoming ? ReleaseValueStatus.Upcoming
                        : readings.Exists(r => r.Actual != null) ? ReleaseValueStatus.Released
                        : ReleaseValueStatus.Pending;
                    return new ReleaseRowValues(status, readings);
                }
            );
    }

    private static ReleaseReading Read(
        ReleaseSeries series,
        List<FredObservation> newestFirst,
        DateOnly? released,
        bool isHeadline
    )
    {
        var newest = newestFirst.FirstOrDefault();
        FredObservation actual = null;
        var previous = newest;
        if (newest != null && released is { } date)
        {
            // A decided rate takes effect the day after the decision, and its daily level repeats the old rate until then:
            // the value of the release is the level dated after it, against the level in force on the day.
            var arrived = series.IsDecidedLevel
                ? newest.Date > date
                : DateOnly.FromDateTime(newest.CreationTime) >= date;
            if (arrived)
            {
                actual = newest;
                previous = series.IsDecidedLevel
                    ? newestFirst.Find(o => o.Date <= date)
                    : newestFirst.ElementAtOrDefault(1);
            }
        }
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

    private sealed record ReleaseSeries(
        Guid Id,
        Guid ReleaseId,
        string SeriesId,
        string Title,
        string Units,
        bool IsDecidedLevel,
        DateOnly? LastReleased
    );
}
