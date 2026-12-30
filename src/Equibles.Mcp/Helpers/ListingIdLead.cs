using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;

namespace Equibles.Mcp.Helpers;

/// <summary>
/// The line that opens an answer asked for by a <see cref="UsListingId"/>. The answer itself prints tickers, which another
/// company can have today, so the opening says whose listing was read.
/// </summary>
public static class ListingIdLead
{
    /// <summary>Null unless the request is a listing ID; the opening is null when no US listing has it.</summary>
    public static Func<Task<string>> For(
        EquityIssuerRepository issuers,
        string requested,
        CancellationToken cancellationToken = default
    ) =>
        UsListingId.TryParse(requested, out var listingId)
            ? async () =>
            {
                var (stock, listing) = await issuers.ResolveUsListingById(
                    listingId,
                    cancellationToken
                );
                return listing == null
                    ? null
                    : UsListingId.Describe(MarkdownTable.EscapeCell(stock.Name), listing);
            }
            : null;
}
