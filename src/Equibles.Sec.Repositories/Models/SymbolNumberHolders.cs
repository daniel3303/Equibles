using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Repositories.Models;

/// <summary>The companies loaded for a set of numbers, and their listings with the symbols in question.</summary>
public sealed class SymbolNumberHolders(
    ILookup<string, Guid> issuersByCusip,
    ILookup<string, SpelledListing> listingsByTicker
)
{
    /// <summary>Whose the number is, seen from the active listing.</summary>
    /// <param name="cusip">In upper case, among the numbers loaded.</param>
    public (SymbolNumberHolder Holder, ClosedSymbolHolder Closed) Of(
        EquityListingReference listing,
        string cusip
    ) =>
        CompanySymbolStartRule.HolderOf(
            listing.EquityIssuerId,
            issuersByCusip[cusip],
            listingsByTicker[listing.ListedTicker]
        );

    /// <summary>The last day of any other company's closed listing with the symbol.</summary>
    public DateOnly LastDelistedOn(EquityListingReference listing) =>
        listingsByTicker[listing.ListedTicker]
            .Where(other => other.EquityIssuerId != listing.EquityIssuerId)
            .Max(other => other.DelistedOn)
        ?? DateOnly.MinValue;
}
