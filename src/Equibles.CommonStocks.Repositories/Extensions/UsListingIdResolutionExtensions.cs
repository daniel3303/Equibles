using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories.Extensions;

/// <summary>
/// Reads the US listing a <see cref="UsListingId"/> names, whatever became of it and whoever has its ticker now, never the
/// line its company trades today.
/// </summary>
public static class UsListingIdResolutionExtensions
{
    /// <summary>The US listing with this ID and its company, or nulls. A listing abroad is read as MIC:TICKER.</summary>
    public static async Task<(EquityIssuer Stock, EquityListing Listing)> ResolveUsListingById(
        this EquityIssuerRepository repository,
        Guid listingId,
        CancellationToken cancellationToken = default
    )
    {
        var issuerId = await repository
            .GetListings()
            .Where(listing =>
                listing.Id == listingId
                && listing.MarketCountryCode == "US"
                && listing.Security.Issuer.Presentation != null
            )
            .Select(listing => (Guid?)listing.Security.EquityIssuerId)
            .SingleOrDefaultAsync(cancellationToken);
        if (issuerId == null)
            return (null, null);
        var stock = await repository
            .GetAll()
            .SingleAsync(issuer => issuer.Id == issuerId, cancellationToken);
        var line = stock
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Id == listingId);
        return (stock, line);
    }

    /// <summary>
    /// The ticker of the listing an ID names, while that listing trades and its ticker reads it; null for any other
    /// symbol. A read of a current state takes it in place of the ID, so a line that ended never reaches one.
    /// </summary>
    public static async Task<string> TradingTickerOf(
        this EquityIssuerRepository repository,
        string symbol
    )
    {
        if (!UsListingId.TryParse(symbol, out var listingId))
            return null;
        var (stock, line) = await repository.ResolveUsListingById(listingId);
        if (line is not { Active: true })
            return null;
        var (reader, _) = await repository.ResolveByTicker(line.Ticker);
        return
            reader?.Id == stock.Id
            && SecondaryTickerPolicy.ResolveExactUsListing(reader, line.Ticker)?.Id == line.Id
            ? line.Ticker
            : null;
    }

    /// <summary>
    /// <paramref name="reply"/>, about a ticker several departed companies had, followed by each line to choose from.
    /// </summary>
    internal static async Task<string> NameFormerLines(
        this EquityIssuerRepository repository,
        string reply,
        string ticker
    )
    {
        var owners = repository.GetRetiredUsTickerOwnerIds(ticker);
        var lines = await repository
            .GetListings()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && listing.Ticker == ticker
                && owners.Contains(listing.Security.EquityIssuerId)
            )
            .OrderBy(listing => listing.DelistedOn)
            .ThenBy(listing => listing.Id)
            .Select(listing => new { Company = listing.Security.Issuer.Name, Listing = listing })
            .AsNoTracking()
            .ToListAsync();
        return $"{reply} Name the listing by its ID: "
            + string.Join(
                "; ",
                lines.Select(line => UsListingId.Describe(line.Company, line.Listing))
            )
            + ".";
    }
}
