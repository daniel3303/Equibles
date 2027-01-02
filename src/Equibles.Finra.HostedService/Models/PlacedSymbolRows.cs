using Equibles.CommonStocks.Data.Models;

namespace Equibles.Finra.HostedService.Models;

/// <summary>One dataset's rows under one active listing's reused symbol that share one outcome.</summary>
/// <param name="ClosedListingId">The closed listing they belong to, or null when they are unresolved.</param>
public sealed record PlacedSymbolRows(
    Guid ListingId,
    CompanySymbolDataset Dataset,
    CompanySymbolRowOutcome Outcome,
    Guid? ClosedListingId,
    DateOnly FirstOn,
    DateOnly LastOn,
    int Count
)
{
    /// <summary>Whether the rows are proven to be the closed listing's, and so leave the active one.</summary>
    public bool Leaves => ClosedListingId != null;
}
