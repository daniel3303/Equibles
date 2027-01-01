using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.Repositories.Releases;

/// <summary>
/// Actual, previous and forward figures for calendar rows. Revisions overwrite observations, so their values are
/// stated on upcoming rows and each release's most recent one. Figures on record before a release stay with it.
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
        var requested = rows.ToHashSet();
        var releaseIds = requested.Select(row => row.ReleaseId).Distinct().ToList();
        if (releaseIds.Count == 0)
            return new Dictionary<(Guid, DateOnly), ReleaseRowValues>();

        var requestedDates = requested.Select(row => row.Date).Distinct().ToList();
        var dates = await releaseDateRepository
            .GetMostRecent(releaseIds, today)
            .Union(
                releaseDateRepository
                    .GetAll()
                    .Where(d =>
                        releaseIds.Contains(d.FredReleaseId) && requestedDates.Contains(d.Date)
                    )
            )
            .Select(d => new ReleasedDate(
                d.FredReleaseId,
                d.Date,
                d.ReferencePeriod,
                d.ReleaseStage
            ))
            .ToListAsync(cancellationToken);
        var mostRecent = dates
            .Where(d => d.Date <= today)
            .GroupBy(d => d.ReleaseId)
            .ToDictionary(group => group.Key, group => group.MaxBy(d => d.Date));
        var forward = await LoadForwardFigures(
            releaseDateRepository.ForwardFigures,
            dates.Where(d => requested.Contains((d.ReleaseId, d.Date))),
            cancellationToken
        );
        bool StatesValues((Guid ReleaseId, DateOnly Date) row) =>
            row.Date > today || mostRecent.GetValueOrDefault(row.ReleaseId)?.Date == row.Date;

        var valued = requested.Where(StatesValues).Select(row => row.ReleaseId).Distinct().ToList();
        var series =
            valued.Count == 0
                ? []
                : await seriesRepository
                    .GetAll()
                    .Where(s => valued.Contains(s.FredRelease.Id) && !s.Discontinued)
                    .OrderBy(s => s.SeriesId)
                    .Select(s => new ReleaseSeries(
                        s.Id,
                        s.FredRelease.Id,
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
                var figures = forward.GetValueOrDefault(row, []);
                if (!StatesValues(row))
                    return new ReleaseRowValues(ReleaseValueStatus.Past, [])
                    {
                        ForwardFigures = figures,
                    };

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
                return new ReleaseRowValues(status, readings) { ForwardFigures = figures };
            }
        );
    }

    private static async Task<
        Dictionary<(Guid ReleaseId, DateOnly Date), IReadOnlyList<ReleaseForwardFigure>>
    > LoadForwardFigures(
        FredForwardFigureRepository repository,
        IEnumerable<ReleasedDate> dates,
        CancellationToken cancellationToken
    )
    {
        // Unrecognized period wording is still a stated period; only a blank period can match by announcement date.
        var targets = dates
            .Select(d => new FigureTarget(
                d.ReleaseId,
                d.Date,
                StatedPeriod.FirstDay(d.ReferencePeriod),
                string.IsNullOrWhiteSpace(d.ReferencePeriod),
                d.ReleaseStage
            ))
            .Where(t => t.Period.HasValue || t.MatchByDate)
            .ToList();
        if (targets.Count == 0)
            return [];

        var releaseIds = targets.Select(t => t.ReleaseId).Distinct().ToList();
        var periods = targets.Select(t => t.Period).OfType<DateOnly>().Distinct().ToList();
        var announcementDates = targets
            .Where(t => t.MatchByDate)
            .Select(t => t.Date)
            .Distinct()
            .ToList();
        var candidates = await repository
            .GetBefore(releaseIds, periods, announcementDates, targets.Max(t => t.Date))
            .Select(f => new FigureCandidate(
                f.FredReleaseId,
                f.FredRelease.CountryCode,
                f.SourceKey,
                f.EvidenceFingerprint,
                f.ReadAt,
                f.AnnouncementDate,
                new ReleaseForwardFigure(
                    f.FredSeries.SeriesId,
                    f.Kind,
                    f.Measure,
                    f.Value,
                    f.Units,
                    f.TargetPeriod,
                    f.ReleaseStage,
                    f.PublishedOn,
                    f.MatchesSeriesMeasureAndUnits
                )
            ))
            .ToListAsync(cancellationToken);
        var byRelease = candidates.ToLookup(f => f.ReleaseId);
        return targets.ToDictionary(
            t => (t.ReleaseId, t.Date),
            IReadOnlyList<ReleaseForwardFigure> (t) =>
                byRelease[t.ReleaseId]
                    .Where(f =>
                        (
                            t.MatchByDate
                                ? f.AnnouncementDate == t.Date
                                : f.Figure.TargetPeriod == t.Period
                        )
                        // A quarter's successive estimates share a period. Staged evidence
                        // needs the publisher to state the matching stage on the calendar row.
                        && (
                            f.Figure.ReleaseStage == null
                            || (!t.MatchByDate && f.Figure.ReleaseStage == t.Stage)
                        )
                        && ForwardFigureCutoff.IsBefore(
                            f.Figure.PublishedOn,
                            f.ReadAt,
                            t.Date,
                            f.Country
                        )
                    )
                    .OrderByDescending(f => f.Figure.PublishedOn)
                    .ThenByDescending(f => f.ReadAt)
                    .ThenBy(f => f.EvidenceFingerprint, StringComparer.Ordinal)
                    .ThenBy(f => f.Figure.TargetPeriod)
                    .ThenBy(f => f.Figure.ReleaseStage, StringComparer.Ordinal)
                    .ThenBy(f => f.AnnouncementDate)
                    .ThenBy(f => f.Figure.Value)
                    .ThenBy(f => f.Figure.Units, StringComparer.Ordinal)
                    .ThenBy(f => f.Figure.MatchesSeriesMeasureAndUnits)
                    .DistinctBy(f =>
                        (f.Figure.SeriesId, f.Figure.Kind, f.SourceKey, f.Figure.Measure)
                    )
                    .OrderBy(f => f.Figure.SeriesId, StringComparer.Ordinal)
                    .ThenBy(f => f.Figure.Kind)
                    .ThenBy(f => f.Figure.Measure)
                    .ThenBy(f => f.SourceKey, StringComparer.Ordinal)
                    .Select(f => f.Figure)
                    .ToList()
        );
    }

    private sealed record FigureTarget(
        Guid ReleaseId,
        DateOnly Date,
        DateOnly? Period,
        bool MatchByDate,
        string Stage
    );

    private sealed record FigureCandidate(
        Guid ReleaseId,
        string Country,
        string SourceKey,
        string EvidenceFingerprint,
        DateTimeOffset ReadAt,
        DateOnly AnnouncementDate,
        ReleaseForwardFigure Figure
    );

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
    // says nothing about when either was published. A revision shares the advance's period, so the
    // period alone cannot confirm the revised value arrived.
    private static bool IsPrintOf(
        FredObservation newest,
        FredObservation before,
        ReleasedDate released
    ) =>
        string.IsNullOrWhiteSpace(released.ReferencePeriod)
        || released.ReleaseStage is not (null or FredReleaseDate.AdvanceStage)
            ? DateOnly.FromDateTime(newest.CreationTime) >= released.Date
                && before != null
                && newest.CreationTime - before.CreationTime > ImportBatch
            : newest.Date == StatedPeriod.FirstDay(released.ReferencePeriod);

    private sealed record ReleasedDate(
        Guid ReleaseId,
        DateOnly Date,
        string ReferencePeriod,
        string ReleaseStage
    );

    private sealed record ReleaseSeries(
        Guid Id,
        Guid ReleaseId,
        string SeriesId,
        string Title,
        string Units,
        bool IsDecidedLevel
    );
}
