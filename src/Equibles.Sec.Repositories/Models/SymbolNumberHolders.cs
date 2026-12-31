using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Repositories.Models;

/// <summary>The companies loaded for a set of numbers, and their listings with the symbols in question.</summary>
public sealed class SymbolNumberHolders(
    ILookup<string, Guid> issuersByCusip,
    IReadOnlyDictionary<string, ILookup<Guid, SpelledListing>> listingsByTicker
)
{
    /// <summary>Whose the number is, seen from the active listing.</summary>
    /// <param name="cusip">In upper case, among the numbers loaded.</param>
    public (SymbolNumberHolder Holder, Guid? ClosedListingId, Guid? ClosedIssuerId) Of(
        EquityListingReference listing,
        string cusip
    ) =>
        CompanySymbolStartRule.HolderOf(
            listing.EquityIssuerId,
            issuersByCusip[cusip],
            listingsByTicker[listing.ListedTicker]
        );
}
