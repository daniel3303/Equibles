using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories.Models;

namespace Equibles.Holdings.Mcp.Helpers;

/// <summary>
/// The current holder reads merge sources and quarters kept by company and ticker. Where two listings of a company had one
/// ticker, they cannot say which of the two a disclosure was about.
/// </summary>
internal static class SharedListingTicker
{
    /// <summary>Why <paramref name="line"/> has no <paramref name="what"/> of its own; null when it has one.</summary>
    public static string Miss(NamedUsLine line, string what) =>
        line is not { Days.Siblings.Count: > 0 }
            ? null
            : $"{UsListingId.Describe(line.Stock.Name, line.Listing)}: its company had another US listing under this ticker and its {what} is kept by ticker, so it cannot be read for this one listing."
                + (
                    line.Listing.Active
                        ? $" Ask for {line.Listing.Ticker} to read the company's current one."
                        : ""
                );
}
