using Equibles.CommonStocks.Data.Models;

namespace Equibles.Finra.HostedService.Models;

/// <summary>The dates of one dataset's rows under a reused symbol that share one outcome, in order.</summary>
/// <param name="ClosedListingId">The closed listing they belong to, or null when they are unresolved.</param>
public sealed record PlacedSymbolRows(
    CompanySymbolDataset Dataset,
    CompanySymbolRowOutcome Outcome,
    Guid? ClosedListingId,
    IReadOnlyList<DateOnly> Dates
)
{
    /// <summary>Whether the rows are proven to be the closed listing's, and so leave the active one.</summary>
    public bool Leaves => ClosedListingId != null;
}
