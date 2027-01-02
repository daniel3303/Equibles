namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// A listing with its first stored price. Public and unsealed because the proxy convention validates
/// every type a SqlQuery materializes.
/// </summary>
public class ListingFirstTradingDay
{
    public Guid EquityListingId { get; set; }

    public DateOnly FirstTradedOn { get; set; }
}
