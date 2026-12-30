using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.Mcp.Contracts;

/// <summary>
/// Optional, implemented by a host's <see cref="IRetiredTickerSource"/> that knows better than the recorded dates which
/// days of a line's stored history are its own and which another holder of its ticker left on it.
/// </summary>
public interface IUsListingDaysSource
{
    /// <summary>The line's own days, or null where the recorded dates are all there is.</summary>
    Task<UsListingDays> OwnDays(EquityListing listing);
}
