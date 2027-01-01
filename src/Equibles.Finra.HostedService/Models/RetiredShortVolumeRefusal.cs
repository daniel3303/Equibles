using Equibles.CommonStocks.Data.Models;

namespace Equibles.Finra.HostedService.Models;

/// <summary>A retired listing the backfill files nothing for, and why.</summary>
public sealed record RetiredShortVolumeRefusal(
    EquityListingReference Listing,
    DateOnly DelistedOn,
    RetiredShortVolumeRefusalReason Reason
);
