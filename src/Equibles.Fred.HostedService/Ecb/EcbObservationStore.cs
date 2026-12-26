using Equibles.Fred.Data.Models;
using Equibles.Fred.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.HostedService.Ecb;

// Applies an ECB series' observations and updates its first and last valued dates in the caller's single SaveChanges,
// so an interruption never leaves ObservationStart or ObservationEnd pointing at an emptied period.
public static class EcbObservationStore
{
    public static async Task<(int Added, int Revised)> Store(
        FredObservationRepository observationRepo,
        FredSeries series,
        IReadOnlyList<IndicatorPoint> points,
        DateTime updatedAtUtc,
        CancellationToken cancellationToken
    )
    {
        var seenDates = new HashSet<DateOnly>(points.Count);
        if (points.FirstOrDefault(point => !seenDates.Add(point.Date)) is { } duplicate)
        {
            throw new InvalidDataException(
                $"Duplicate observation date {duplicate.Date:yyyy-MM-dd} for series {series.SeriesId}."
            );
        }

        series.LastUpdated = updatedAtUtc;
        if (points.Count == 0)
            return (0, 0);
        var stored = await observationRepo
            .GetBySeries(series, points.Min(point => point.Date), points.Max(point => point.Date))
            .ToDictionaryAsync(observation => observation.Date, cancellationToken);
        int added = 0,
            revised = 0;
        var cleared = new List<DateOnly>();
        foreach (var point in points)
        {
            // A period the ECB states without a value is stored without one, as FRED's missing days are, and clears a
            // value previously stored for it.
            if (stored.TryGetValue(point.Date, out var observation))
            {
                if (observation.Value == point.Value)
                    continue;
                if (point.Value == null)
                    cleared.Add(point.Date);
                observation.Value = point.Value;
                revised++;
                continue;
            }
            observationRepo.Add(
                new FredObservation
                {
                    FredSeries = series,
                    FredSeriesId = series.Id,
                    Date = point.Date,
                    Value = point.Value,
                }
            );
            added++;
        }
        var valued = points
            .Where(point => point.Value != null)
            .Select(point => point.Date)
            .ToList();
        DateOnly? first = valued.Count > 0 ? valued.Min() : null;
        DateOnly? last = valued.Count > 0 ? valued.Max() : null;
        DateOnly? keptFirst = series.ObservationStart;
        DateOnly? keptLast = series.ObservationEnd;
        if (cleared.Count > 0)
        {
            // The emptied rows are not saved yet, so the periods still holding a value are read without them.
            var kept = observationRepo
                .GetBySeries(series)
                .Where(observation =>
                    observation.Value != null && !cleared.Contains(observation.Date)
                );
            keptFirst = await kept.MinAsync(
                observation => (DateOnly?)observation.Date,
                cancellationToken
            );
            keptLast = await kept.MaxAsync(
                observation => (DateOnly?)observation.Date,
                cancellationToken
            );
        }
        series.ObservationStart = first == null || keptFirst < first ? keptFirst : first;
        series.ObservationEnd = last == null || keptLast > last ? keptLast : last;
        return (added, revised);
    }
}
