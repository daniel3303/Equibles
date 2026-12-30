using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Calendars;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Adopts legacy hashed whole-universe partition markers onto <see cref="FinraImportScope.WholeUniverseKey"/>,
/// reconciles per-listing coverage claims, and manages owed-range coalescing and cursor advancement.
/// </summary>
internal static class FinraListingCoverageCoordinator
{
    public static DateOnly ToWeekStart(DateOnly date)
    {
        var offset = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-offset);
    }

    public static DateOnly RecentSessionCutoff(DateOnly endDate, int recentSessions)
    {
        if (recentSessions <= 0)
            return endDate.AddDays(1);

        var date = endDate;
        var count = 0;
        while (true)
        {
            if (UsMarketCalendar.IsTradingDay(date))
            {
                count++;
                if (count >= recentSessions)
                    return date;
            }
            date = date.AddDays(-1);
        }
    }

    public static bool HasDailyTradingDaysInRange(DateOnly from, DateOnly through) =>
        from <= through && UsMarketCalendar.PreviousOrSameTradingDay(through) >= from;

    public static bool HasDeepDebt(
        FinraListingCoverage row,
        DateOnly floor,
        DateOnly recentSessionCutoff
    )
    {
        if (row.OwedFrom is not { } owedFrom || row.OwedThrough is not { } owedThrough)
            return false;

        var effectiveFrom = owedFrom > floor ? owedFrom : floor;
        var deepLimit = recentSessionCutoff.AddDays(-1);
        var effectiveThrough = owedThrough < deepLimit ? owedThrough : deepLimit;
        return HasDailyTradingDaysInRange(effectiveFrom, effectiveThrough);
    }

    public static bool IsDeepDrainDue(
        IEnumerable<FinraListingCoverage> owedRows,
        DateOnly floor,
        DateOnly recentSessionCutoff,
        DateTime now,
        int coalesceDays
    )
    {
        var cutoff = now - TimeSpan.FromDays(Math.Max(0, coalesceDays));
        DateTime? oldest = null;
        foreach (var row in owedRows)
        {
            if (!HasDeepDebt(row, floor, recentSessionCutoff) || row.OwedSince is not { } owedSince)
                continue;
            if (oldest == null || owedSince < oldest.Value)
                oldest = owedSince;
        }

        return oldest is { } value && value <= cutoff;
    }

    public static void OweRange(
        FinraListingCoverage row,
        DateOnly from,
        DateOnly through,
        DateTime now
    )
    {
        if (from > through)
            return;

        row.OwedFrom =
            row.OwedFrom is { } existingFrom && existingFrom < from ? existingFrom : from;
        row.OwedThrough =
            row.OwedThrough is { } existingThrough && existingThrough > through
                ? existingThrough
                : through;
        row.OwedSince =
            row.OwedSince is { } existingSince && existingSince < now ? existingSince : now;
        if (row.LastConflictDate is { } conflict && conflict >= from && conflict <= through)
            row.LastConflictDate = null;
        row.UpdatedAt = now;
    }

    public static void ClearOwed(FinraListingCoverage row, DateTime now)
    {
        row.OwedFrom = null;
        row.OwedThrough = null;
        row.OwedSince = null;
        row.UpdatedAt = now;
    }

    public static bool PruneEmptyDailyRange(
        FinraListingCoverage row,
        DateOnly floor,
        DateOnly endDate,
        DateTime now
    )
    {
        if (row.OwedFrom is not { } owedFrom || row.OwedThrough is not { } owedThrough)
            return false;

        var effectiveFrom = owedFrom > floor ? owedFrom : floor;
        var effectiveThrough = owedThrough < endDate ? owedThrough : endDate;
        if (HasDailyTradingDaysInRange(effectiveFrom, effectiveThrough))
            return false;

        ClearOwed(row, now);
        return true;
    }

    public static bool AdvanceDailyCursor(
        FinraListingCoverage row,
        DateOnly processedDate,
        DateOnly floor,
        DateTime now
    )
    {
        if (row.OwedFrom is not { } owedFrom || row.OwedThrough is not { } owedThrough)
            return false;

        var highestOwedTradingDay = UsMarketCalendar.PreviousOrSameTradingDay(owedThrough);
        if (highestOwedTradingDay > processedDate)
            return false;

        var effectiveFrom = owedFrom > floor ? owedFrom : floor;
        var nextThrough = UsMarketCalendar.PreviousTradingDay(processedDate);
        if (nextThrough < effectiveFrom)
        {
            ClearOwed(row, now);
        }
        else
        {
            row.OwedThrough = nextThrough;
            row.UpdatedAt = now;
        }
        return true;
    }

    public static bool PruneEmptyWeeklyRange(
        FinraListingCoverage row,
        DateOnly startWeek,
        DateOnly endWeek,
        DateTime now
    )
    {
        if (row.OwedFrom is not { } owedFrom || row.OwedThrough is not { } owedThrough)
            return false;

        var effectiveFrom = owedFrom > startWeek ? owedFrom : startWeek;
        var effectiveThrough = owedThrough < endWeek ? owedThrough : endWeek;
        if (ToWeekStart(effectiveThrough) >= effectiveFrom)
            return false;

        ClearOwed(row, now);
        return true;
    }

    public static bool AdvanceWeeklyCursor(
        FinraListingCoverage row,
        DateOnly processedWeek,
        DateOnly startWeek,
        DateTime now
    )
    {
        if (row.OwedFrom is not { } owedFrom || row.OwedThrough is not { } owedThrough)
            return false;

        var highestOwedWeek = ToWeekStart(owedThrough);
        if (highestOwedWeek > processedWeek)
            return false;

        var effectiveFrom = owedFrom > startWeek ? owedFrom : startWeek;
        var nextThrough = processedWeek.AddDays(-7);
        if (nextThrough < effectiveFrom)
        {
            ClearOwed(row, now);
        }
        else
        {
            row.OwedThrough = nextThrough;
            row.UpdatedAt = now;
        }
        return true;
    }

    public static async Task AdoptAndReconcile(
        FinraListingCoverageRepository coverageRepo,
        FinraImportPartitionRepository partitionRepo,
        string dataset,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        DateOnly floor,
        DateOnly endDate,
        DateTime now,
        bool isWeekly,
        CancellationToken cancellationToken
    )
    {
        if (tickerMap.Count == 0)
            return;

        var hasCoverage = await coverageRepo.GetByDataset(dataset).AnyAsync(cancellationToken);
        if (!hasCoverage)
        {
            await AdoptFirstRun(
                coverageRepo,
                partitionRepo,
                dataset,
                tickerMap,
                floor,
                endDate,
                now,
                isWeekly,
                cancellationToken
            );
            return;
        }

        await ReconcileClaims(
            coverageRepo,
            partitionRepo,
            dataset,
            tickerMap,
            floor,
            endDate,
            now,
            isWeekly,
            cancellationToken
        );
    }

    private static async Task AdoptFirstRun(
        FinraListingCoverageRepository coverageRepo,
        FinraImportPartitionRepository partitionRepo,
        string dataset,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        DateOnly floor,
        DateOnly endDate,
        DateTime now,
        bool isWeekly,
        CancellationToken cancellationToken
    )
    {
        var universePartitions = await partitionRepo
            .GetAll()
            .Where(p =>
                p.Dataset == dataset
                && p.ScopeKey.StartsWith(FinraImportScope.ListingUniversePrefix)
            )
            .ToListAsync(cancellationToken);

        var existingWhole = universePartitions
            .Where(p => p.ScopeKey == FinraImportScope.WholeUniverseKey)
            .ToDictionary(p => p.PartitionDate);
        var legacyRows = universePartitions
            .Where(p => p.ScopeKey != FinraImportScope.WholeUniverseKey)
            .ToList();

        foreach (var group in legacyRows.GroupBy(p => p.PartitionDate))
        {
            var firstImportedAt = group.Min(p => p.FirstImportedAt ?? p.ImportedAt);
            var importedAt = group.Max(p => p.ImportedAt);
            if (existingWhole.TryGetValue(group.Key, out var whole))
            {
                var existingFirst = whole.FirstImportedAt ?? whole.ImportedAt;
                whole.FirstImportedAt =
                    firstImportedAt < existingFirst ? firstImportedAt : existingFirst;
                if (importedAt > whole.ImportedAt)
                    whole.ImportedAt = importedAt;
            }
            else
            {
                partitionRepo.Add(
                    new FinraImportPartition
                    {
                        Dataset = dataset,
                        PartitionDate = group.Key,
                        ScopeKey = FinraImportScope.WholeUniverseKey,
                        FirstImportedAt = firstImportedAt,
                        ImportedAt = importedAt,
                    }
                );
            }
        }

        DateOnly? owedFrom = null;
        DateOnly? owedThrough = null;
        DateTime? owedSince = null;

        var markedLegacyDates = legacyRows
            .Where(p => p.PartitionDate >= floor && p.PartitionDate <= endDate)
            .Select(p => p.PartitionDate)
            .ToHashSet();

        if (markedLegacyDates.Count > 0)
        {
            var legacyScopeKey = FinraImportScope.ResolveListingUniverse(tickerMap);
            var legacyCoveredDates = legacyRows
                .Where(p =>
                    p.ScopeKey == legacyScopeKey
                    && p.PartitionDate >= floor
                    && p.PartitionDate <= endDate
                )
                .Select(p => p.PartitionDate)
                .ToHashSet();

            if (!markedLegacyDates.IsSubsetOf(legacyCoveredDates))
            {
                if (legacyCoveredDates.Count > 0)
                {
                    var oldestCovered = legacyCoveredDates.Min();
                    var tailThrough = isWeekly
                        ? oldestCovered.AddDays(-7)
                        : oldestCovered.AddDays(-1);
                    if (tailThrough >= floor)
                    {
                        owedFrom = floor;
                        owedThrough = tailThrough;
                        owedSince = now;
                    }
                    else
                    {
                        var uncovered = markedLegacyDates
                            .Where(date => !legacyCoveredDates.Contains(date))
                            .ToList();
                        owedFrom = uncovered.Min();
                        owedThrough = uncovered.Max();
                        owedSince = now;
                    }
                }
                else
                {
                    owedFrom = floor;
                    owedThrough = endDate;
                    owedSince = now;
                }
            }
        }

        var seen = new HashSet<(Guid, string)>();
        foreach (var (ticker, listing) in tickerMap)
        {
            if (!seen.Add((listing.EquityListingId, ticker)))
                continue;

            coverageRepo.Add(
                new FinraListingCoverage
                {
                    Dataset = dataset,
                    EquityListingId = listing.EquityListingId,
                    SourceTicker = ticker,
                    OwedFrom = owedFrom,
                    OwedThrough = owedThrough,
                    OwedSince = owedSince,
                    AbsentSince = null,
                    UpdatedAt = now,
                }
            );
        }

        await coverageRepo.SaveChanges();
    }

    private static async Task ReconcileClaims(
        FinraListingCoverageRepository coverageRepo,
        FinraImportPartitionRepository partitionRepo,
        string dataset,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        DateOnly floor,
        DateOnly endDate,
        DateTime now,
        bool isWeekly,
        CancellationToken cancellationToken
    )
    {
        var existingRows = await coverageRepo.GetByDataset(dataset).ToListAsync(cancellationToken);
        var byKey = existingRows.ToDictionary(row => (row.EquityListingId, row.SourceTicker));
        var hasWholeUniverseMarkers = await partitionRepo
            .GetRange(dataset, FinraImportScope.WholeUniverseKey, floor, endDate)
            .AnyAsync(cancellationToken);

        var existingActiveCount = existingRows.Count(row => row.AbsentSince == null);
        // Protect against a transient bad directory read marking the whole market absent.
        var skipAbsenceMarking =
            existingActiveCount > 0 && tickerMap.Count * 2 < existingActiveCount;

        var activeKeys = new HashSet<(Guid, string)>();
        var changed = false;

        foreach (var (ticker, listing) in tickerMap)
        {
            var key = (listing.EquityListingId, ticker);
            if (!activeKeys.Add(key))
                continue;

            if (!byKey.TryGetValue(key, out var row))
            {
                coverageRepo.Add(
                    new FinraListingCoverage
                    {
                        Dataset = dataset,
                        EquityListingId = listing.EquityListingId,
                        SourceTicker = ticker,
                        OwedFrom = hasWholeUniverseMarkers ? floor : null,
                        OwedThrough = hasWholeUniverseMarkers ? endDate : null,
                        OwedSince = hasWholeUniverseMarkers ? now : null,
                        AbsentSince = null,
                        UpdatedAt = now,
                    }
                );
                changed = true;
            }
            else if (row.AbsentSince is { } absentSince)
            {
                var returnFrom = DateOnly.FromDateTime(absentSince).AddDays(-7);
                if (isWeekly)
                    returnFrom = ToWeekStart(returnFrom);
                if (returnFrom < floor)
                    returnFrom = floor;

                row.AbsentSince = null;
                row.LastConflictDate = null;
                if (hasWholeUniverseMarkers && returnFrom <= endDate)
                    OweRange(row, returnFrom, endDate, now);
                row.UpdatedAt = now;
                changed = true;
            }
        }

        if (!skipAbsenceMarking)
        {
            foreach (var row in existingRows)
            {
                if (
                    row.AbsentSince == null
                    && !activeKeys.Contains((row.EquityListingId, row.SourceTicker))
                )
                {
                    row.AbsentSince = now;
                    row.UpdatedAt = now;
                    changed = true;
                }
            }
        }

        if (changed)
            await coverageRepo.SaveChanges();
    }
}
