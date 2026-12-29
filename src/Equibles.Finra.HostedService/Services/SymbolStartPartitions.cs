using Equibles.Finra.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Reopens the FINRA dates a symbol start kept from its listing, once they are the listing's again.
/// </summary>
internal static class SymbolStartPartitions
{
    /// <summary>Drops the complete markers of every daily and weekly file of the dates.</summary>
    /// <returns>The number of daily and weekly partitions the next imports read again.</returns>
    public static async Task<int> Reopen(
        FinraImportPartitionRepository partitions,
        DateOnly from,
        DateOnly through,
        CancellationToken cancellationToken
    )
    {
        // Short interest needs none: its import re-fetches every stored date's missing listings.
        // A weekly partition is keyed by its week's first day, which may fall before the first
        // withdrawn date; the import reads only the weeks FINRA still publishes.
        var reopened = 0;
        foreach (
            var (dataset, first) in new[]
            {
                (ShortVolumeImportService.Dataset, from),
                (OffExchangeVolumeImportService.Dataset, from.AddDays(-6)),
            }
        )
        {
            foreach (
                var prefix in new[]
                {
                    FinraImportScope.ListingUniversePrefix,
                    FinraImportScope.ListingFilterPrefix,
                }
            )
            {
                reopened += await partitions
                    .GetRangeByScopePrefix(dataset, prefix, first, through)
                    .ExecuteDeleteAsync(cancellationToken);
            }
        }
        return reopened;
    }
}
