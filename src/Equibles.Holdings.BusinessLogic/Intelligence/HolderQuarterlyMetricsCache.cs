using System.Globalization;
using Equibles.Holdings.BusinessLogic.Signals;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Intelligence;

/// <summary>
/// Compact per-holder measurements shared across stocks for one closed quarter: one quarter holds
/// ~9,000 filers (~250 KB) and changes only when the intelligence drain advances
/// <see cref="HolderIntelligenceQuarterState.ComputedAt"/>.
/// </summary>
internal readonly record struct HolderQuarterMetricsSummary(
    long EquityAum,
    HolderStyleBand StyleBand,
    HolderTurnoverBand TurnoverBand,
    HolderHorizonBand HorizonBand
);

internal static class HolderQuarterlyMetricsCache
{
    internal static async Task<
        Dictionary<DateOnly, Dictionary<Guid, HolderQuarterMetricsSummary>>
    > LoadByQuarters(
        InstitutionalHolderRepository holderRepository,
        IMemoryCache memoryCache,
        IReadOnlyCollection<Guid> holderIds,
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken
    )
    {
        var result = new Dictionary<DateOnly, Dictionary<Guid, HolderQuarterMetricsSummary>>();
        var dates = reportDates.Distinct().ToList();
        if (holderIds.Count == 0 || dates.Count == 0)
            return result;

        if (memoryCache == null)
        {
            await LoadDirect(holderRepository, holderIds, dates, result, cancellationToken);
            return result;
        }

        var states = await holderRepository
            .GetComputedIntelligenceQuarters()
            .AsNoTracking()
            .Where(state => dates.Contains(state.ReportDate))
            .Select(state => new { state.ReportDate, state.ComputedAt })
            .ToDictionaryAsync(
                state => state.ReportDate,
                state => state.ComputedAt.GetValueOrDefault(),
                cancellationToken
            );

        var unstated = new List<DateOnly>();
        var missingStated = new List<(DateOnly ReportDate, DateTime ComputedAt, string Key)>();
        foreach (var date in dates)
        {
            if (!states.TryGetValue(date, out var computedAt))
            {
                unstated.Add(date);
                continue;
            }
            var key = CacheKey(date, computedAt);
            if (
                memoryCache.TryGetValue(
                    key,
                    out Dictionary<Guid, HolderQuarterMetricsSummary> cached
                )
            )
            {
                result[date] = cached;
            }
            else
            {
                missingStated.Add((date, computedAt, key));
            }
        }

        if (missingStated.Count > 0)
        {
            var missingDates = missingStated.Select(item => item.ReportDate).ToList();
            var rows = await holderRepository
                .GetQuarterlyMetrics(missingDates)
                .AsNoTracking()
                .Select(row => new
                {
                    row.ReportDate,
                    row.InstitutionalHolderId,
                    row.EquityAum,
                    row.StyleBand,
                    row.TurnoverBand,
                    row.HorizonBand,
                })
                .ToListAsync(cancellationToken);
            var byDate = rows.GroupBy(row => row.ReportDate)
                .ToDictionary(
                    group => group.Key,
                    group =>
                        group.ToDictionary(
                            row => row.InstitutionalHolderId,
                            row => new HolderQuarterMetricsSummary(
                                row.EquityAum,
                                row.StyleBand,
                                row.TurnoverBand,
                                row.HorizonBand
                            )
                        )
                );
            foreach (var item in missingStated)
            {
                var map = byDate.GetValueOrDefault(item.ReportDate) ?? [];
                memoryCache.Set(item.Key, map, HolderSignalsReader.CacheDuration);
                result[item.ReportDate] = map;
            }
        }

        if (unstated.Count > 0)
            await LoadDirect(holderRepository, holderIds, unstated, result, cancellationToken);

        return result;
    }

    internal static async Task<Dictionary<Guid, HolderQuarterMetricsSummary>> LoadQuarter(
        InstitutionalHolderRepository holderRepository,
        IMemoryCache memoryCache,
        IReadOnlyCollection<Guid> holderIds,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        var byDate = await LoadByQuarters(
            holderRepository,
            memoryCache,
            holderIds,
            [reportDate],
            cancellationToken
        );
        return byDate.GetValueOrDefault(reportDate) ?? [];
    }

    private static async Task LoadDirect(
        InstitutionalHolderRepository holderRepository,
        IReadOnlyCollection<Guid> holderIds,
        IReadOnlyCollection<DateOnly> dates,
        Dictionary<DateOnly, Dictionary<Guid, HolderQuarterMetricsSummary>> target,
        CancellationToken cancellationToken
    )
    {
        var rows = await holderRepository
            .GetQuarterlyMetrics(holderIds, dates)
            .AsNoTracking()
            .Select(row => new
            {
                row.ReportDate,
                row.InstitutionalHolderId,
                row.EquityAum,
                row.StyleBand,
                row.TurnoverBand,
                row.HorizonBand,
            })
            .ToListAsync(cancellationToken);
        foreach (var group in rows.GroupBy(row => row.ReportDate))
        {
            target[group.Key] = group.ToDictionary(
                row => row.InstitutionalHolderId,
                row => new HolderQuarterMetricsSummary(
                    row.EquityAum,
                    row.StyleBand,
                    row.TurnoverBand,
                    row.HorizonBand
                )
            );
        }
    }

    private static string CacheKey(DateOnly reportDate, DateTime computedAt) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"holdings:quarter-metrics:{reportDate:O}:{computedAt.Ticks}"
        );
}
