using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.Mcp.Contracts;

/// <summary>
/// Optional, implemented by a host's <see cref="IRetiredTickerSource"/> that knows which days of an ended line's stored
/// history are its own and which another holder of its ticker left on it. Without it, a line named by its
/// <see cref="UsListingId"/> keeps to its recorded listing dates.
/// </summary>
public interface IUsListingDaysSource
{
    Task<UsListingDays> OwnDays(EquityListing listing);
}
