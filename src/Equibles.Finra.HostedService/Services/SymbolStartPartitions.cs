using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Records per-listing FINRA coverage debt for dates a symbol start or former symbol newly admits
/// under the stable whole-universe marker, while still reopening legacy filtered-scope partitions.
/// </summary>
internal static class SymbolStartPartitions
{
    /// <summary>
    /// Marks <paramref name="from"/>..<paramref name="through"/> as owed on
    /// <see cref="FinraListingCoverage"/> for both the daily short-volume and weekly off-exchange
    /// datasets (including the 6-day weekly overlap) without saving, so callers commit it in their
    /// own transaction.
    /// </summary>
    public static async Task Owe(
        FinraListingCoverageRepository coverage,
        Guid equityListingId,
        string ticker,
        DateOnly from,
        DateOnly through,
        DateTime now,
        CancellationToken cancellationToken,
        bool markAbsentIfNew = false
    )
    {
        if (from > through)
            return;

        // Short interest needs none: its import re-fetches every stored date's missing listings.
        // A weekly partition is keyed by its week's first day, which may fall up to 6 days before
        // the first newly admitted date.
        foreach (
            var (dataset, owedFrom) in new[]
            {
                (ShortVolumeImportService.Dataset, from),
                (OffExchangeVolumeImportService.Dataset, from.AddDays(-6)),
            }
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = await coverage.Get(dataset, equityListingId, ticker);
            if (existing == null)
            {
                coverage.Add(
                    new FinraListingCoverage
                    {
                        Dataset = dataset,
                        EquityListingId = equityListingId,
                        SourceTicker = ticker,
                        OwedFrom = owedFrom,
                        OwedThrough = through,
                        OwedSince = now,
                        AbsentSince = markAbsentIfNew ? now : null,
                        UpdatedAt = now,
                    }
                );
            }
            else
            {
                FinraListingCoverageCoordinator.OweRange(existing, owedFrom, through, now);
            }
        }
    }

    /// <summary>
    /// Drops only <c>listing-filter:</c> partition markers for filtered deployments; whole-universe
    /// <c>listings:</c> markers are never deleted.
    /// </summary>
    public static async Task<int> ReopenFiltered(
        FinraImportPartitionRepository partitions,
        DateOnly from,
        DateOnly through,
        CancellationToken cancellationToken
    )
    {
        if (from > through)
            return 0;

        var reopened = 0;
        foreach (
            var (dataset, first) in new[]
            {
                (ShortVolumeImportService.Dataset, from),
                (OffExchangeVolumeImportService.Dataset, from.AddDays(-6)),
            }
        )
        {
            reopened += await partitions
                .GetRangeByScopePrefix(
                    dataset,
                    FinraImportScope.ListingFilterPrefix,
                    first,
                    through
                )
                .ExecuteDeleteAsync(cancellationToken);
        }
        return reopened;
    }
}
