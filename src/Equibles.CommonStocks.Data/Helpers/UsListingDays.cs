using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>The days a stored history can be one US listing's own. A null end is open.</summary>
public sealed record UsListingDays(DateOnly? From, DateOnly? Through)
{
    public static readonly UsListingDays Open = new(null, null);

    /// <summary>The recorded listing dates of a line that ended; a line that trades has no bounds.</summary>
    public static UsListingDays Recorded(EquityListing listing) =>
        listing.Active ? Open : new UsListingDays(listing.ListedOn, listing.DelistedOn);
}
