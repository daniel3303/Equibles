using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Calendars;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Adopts legacy whole-universe partition markers (<c>all</c> and <c>listings:*</c>) onto
/// <see cref="FinraImportScope.WholeUniverseKey"/>, reconciles per-listing coverage claims, and
/// manages owed-range coalescing and cursor advancement.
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
        foreach (
            var row in owedRows.Where(row =>
                HasDeepDebt(row, floor, recentSessionCutoff) && row.OwedSince != null
            )
        )
        {
            var owedSince = row.OwedSince.Value;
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
        DateTime now,
        IReadOnlySet<DateOnly> unpublishedWeeks = null
    )
    {
        if (row.OwedFrom is not { } owedFrom || row.OwedThrough is not { } owedThrough)
            return false;

        var highestOwedWeek = ToWeekStart(owedThrough);
        // Unpublished trailing weeks FINRA has not released yet must not pin older published weeks.
        if (unpublishedWeeks != null)
        {
            while (highestOwedWeek > processedWeek && unpublishedWeeks.Contains(highestOwedWeek))
                highestOwedWeek = highestOwedWeek.AddDays(-7);
        }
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

    public static async Task<bool> HasUnadoptedLegacyPartitions(
        FinraImportPartitionRepository partitionRepo,
        string dataset,
        CancellationToken cancellationToken
    )
    {
        var legacyDates = partitionRepo
            .GetAll()
            .Where(p =>
                p.Dataset == dataset
                && (
                    p.ScopeKey == FinraImportScope.AllTickersScope
                    || (
                        p.ScopeKey.StartsWith(FinraImportScope.ListingUniversePrefix)
                        && p.ScopeKey != FinraImportScope.WholeUniverseKey
                    )
                )
            )
            .Select(p => p.PartitionDate);
        var wholeDates = partitionRepo
            .GetAll()
            .Where(p => p.Dataset == dataset && p.ScopeKey == FinraImportScope.WholeUniverseKey)
            .Select(p => p.PartitionDate);
        return await legacyDates
            .Where(date => !wholeDates.Contains(date))
            .AnyAsync(cancellationToken);
    }

    public static async Task AdoptAndReconcile(
        FinraListingCoverageRepository coverageRepo,
        FinraImportPartitionRepository partitionRepo,
        string dataset,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> activeFormerClaims,
        Func<CancellationToken, Task<HashSet<Guid>>> loadStoredListingIds,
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
        var needsAdoption =
            !hasCoverage
            || await HasUnadoptedLegacyPartitions(partitionRepo, dataset, cancellationToken);
        if (needsAdoption)
        {
            await AdoptFirstRun(
                coverageRepo,
                partitionRepo,
                dataset,
                tickerMap,
                loadStoredListingIds,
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
            activeFormerClaims,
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
        Func<CancellationToken, Task<HashSet<Guid>>> loadStoredListingIds,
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
                && (
                    p.ScopeKey == FinraImportScope.AllTickersScope
                    || p.ScopeKey.StartsWith(FinraImportScope.ListingUniversePrefix)
                )
            )
            .ToListAsync(cancellationToken);

        var existingWhole = universePartitions
            .Where(p => p.ScopeKey == FinraImportScope.WholeUniverseKey)
            .ToDictionary(p => p.PartitionDate);
        var legacyRows = universePartitions
            .Where(p => p.ScopeKey != FinraImportScope.WholeUniverseKey)
            .ToList();

        var wholeDatesInRange = existingWhole
            .Keys.Where(date => date >= floor && date <= endDate)
            .ToHashSet();

        foreach (var group in legacyRows.GroupBy(p => p.PartitionDate))
        {
            var firstImportedAt = group.Min(p => p.FirstImportedAt ?? p.ImportedAt);
            var importedAt = group.Max(p => p.ImportedAt);
            if (group.Key >= floor && group.Key <= endDate)
                wholeDatesInRange.Add(group.Key);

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

        // For weekly off-exchange, cap newly seeded claims to the newest marked/published week so
        // unpublished current/future weeks never pin cursor advancement.
        DateOnly? claimUpperBound = isWeekly
            ? (wholeDatesInRange.Count > 0 ? wholeDatesInRange.Max() : null)
            : endDate;

        DateOnly? sharedOwedFrom = null;
        DateOnly? sharedOwedThrough = null;
        HashSet<Guid> storedListingIds = null;
        var oweFullRangeForUnstored = false;

        var legacyInRange = legacyRows
            .Where(p => p.PartitionDate >= floor && p.PartitionDate <= endDate)
            .ToList();
        var markedLegacyDates = legacyInRange.Select(p => p.PartitionDate).ToHashSet();

        if (markedLegacyDates.Count > 0)
        {
            var legacyScopeKey = FinraImportScope.ResolveListingUniverse(tickerMap);
            var legacyCoveredDates = legacyInRange
                .Where(p => p.ScopeKey == legacyScopeKey)
                .Select(p => p.PartitionDate)
                .ToHashSet();

            if (!markedLegacyDates.IsSubsetOf(legacyCoveredDates))
            {
                if (legacyCoveredDates.Count > 0)
                {
                    var uncovered = markedLegacyDates
                        .Where(date => !legacyCoveredDates.Contains(date))
                        .ToList();
                    sharedOwedFrom = uncovered.Min();
                    sharedOwedThrough = uncovered.Max();
                }
                else
                {
                    // Directory churn invalidated the exact legacy hash: avoid replaying the
                    // whole corpus for listings already present in the dataset by measuring gaps
                    // against the most recently imported legacy scope, while giving unstored
                    // listings the full range.
                    var mostRecentScopeKey = legacyInRange
                        .GroupBy(p => p.ScopeKey, StringComparer.Ordinal)
                        .OrderByDescending(g => g.Max(p => p.ImportedAt))
                        .First()
                        .Key;
                    var mostRecentCovered = legacyInRange
                        .Where(p => p.ScopeKey == mostRecentScopeKey)
                        .Select(p => p.PartitionDate)
                        .ToHashSet();
                    var mostRecentUncovered = markedLegacyDates
                        .Where(date => !mostRecentCovered.Contains(date))
                        .ToList();
                    if (mostRecentUncovered.Count > 0)
                    {
                        sharedOwedFrom = mostRecentUncovered.Min();
                        sharedOwedThrough = mostRecentUncovered.Max();
                    }

                    storedListingIds = await loadStoredListingIds(cancellationToken);
                    oweFullRangeForUnstored = true;
                }
            }
        }

        // Load any pre-existing coverage rows (e.g. written by SymbolStartPartitions prior to
        // adoption) so adoption merges into them rather than inserting duplicate keys.
        var existingCoverage = (
            await coverageRepo.GetByDataset(dataset).ToListAsync(cancellationToken)
        ).ToDictionary(row => (row.EquityListingId, row.SourceTicker));

        var seen = new HashSet<(Guid, string)>();
        foreach (var (ticker, listing) in tickerMap)
        {
            var key = (listing.EquityListingId, ticker);
            if (!seen.Add(key))
                continue;

            DateOnly? owedFrom;
            DateOnly? owedThrough;
            if (oweFullRangeForUnstored && !storedListingIds.Contains(listing.EquityListingId))
            {
                if (claimUpperBound is { } upper && floor <= upper)
                {
                    owedFrom = floor;
                    owedThrough = upper;
                }
                else
                {
                    owedFrom = null;
                    owedThrough = null;
                }
            }
            else
            {
                owedFrom = sharedOwedFrom;
                owedThrough = sharedOwedThrough;
            }

            if (existingCoverage.TryGetValue(key, out var existingRow))
            {
                existingRow.AbsentSince = null;
                if (owedFrom is { } from && owedThrough is { } through && from <= through)
                    OweRange(existingRow, from, through, now);
                else
                    existingRow.UpdatedAt = now;
            }
            else
            {
                coverageRepo.Add(
                    new FinraListingCoverage
                    {
                        Dataset = dataset,
                        EquityListingId = listing.EquityListingId,
                        SourceTicker = ticker,
                        OwedFrom = owedFrom,
                        OwedThrough = owedThrough,
                        OwedSince = owedFrom != null ? now : null,
                        AbsentSince = null,
                        UpdatedAt = now,
                    }
                );
            }
        }

        await coverageRepo.SaveChanges();
    }

    private static async Task ReconcileClaims(
        FinraListingCoverageRepository coverageRepo,
        FinraImportPartitionRepository partitionRepo,
        string dataset,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> activeFormerClaims,
        DateOnly floor,
        DateOnly endDate,
        DateTime now,
        bool isWeekly,
        CancellationToken cancellationToken
    )
    {
        var existingRows = await coverageRepo.GetByDataset(dataset).ToListAsync(cancellationToken);
        var byKey = existingRows.ToDictionary(row => (row.EquityListingId, row.SourceTicker));
        var latestMarkedDate = await partitionRepo
            .GetRange(dataset, FinraImportScope.WholeUniverseKey, floor, endDate)
            .Select(p => (DateOnly?)p.PartitionDate)
            .MaxAsync(cancellationToken);
        var hasWholeUniverseMarkers = latestMarkedDate != null;
        DateOnly? claimUpperBound = isWeekly
            ? latestMarkedDate
            : (hasWholeUniverseMarkers ? endDate : null);

        var existingActiveCount = existingRows.Count(row =>
            row.AbsentSince == null
            && !activeFormerClaims.Contains((row.EquityListingId, row.SourceTicker))
        );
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
                var hasDebt = claimUpperBound is { } upper && floor <= upper;
                coverageRepo.Add(
                    new FinraListingCoverage
                    {
                        Dataset = dataset,
                        EquityListingId = listing.EquityListingId,
                        SourceTicker = ticker,
                        OwedFrom = hasDebt ? floor : null,
                        OwedThrough = hasDebt ? claimUpperBound : null,
                        OwedSince = hasDebt ? now : null,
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
                if (claimUpperBound is { } upper && returnFrom <= upper)
                    OweRange(row, returnFrom, upper, now);
                row.UpdatedAt = now;
                changed = true;
            }
        }

        if (!skipAbsenceMarking)
        {
            foreach (var row in existingRows)
            {
                var key = (row.EquityListingId, row.SourceTicker);
                if (
                    row.AbsentSince == null
                    && !activeKeys.Contains(key)
                    && !activeFormerClaims.Contains(key)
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
