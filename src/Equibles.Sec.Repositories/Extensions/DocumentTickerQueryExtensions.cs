using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories.Extensions;

public static class DocumentTickerQueryExtensions
{
    // MIC:TICKER names one listing outside the US, so its documents are that issuer's; chunks keep the
    // presentation ticker they were cut under, which is why venue scopes filter by document, not ticker.
    public static bool IsVenueSymbol(string symbol) =>
        EquityListingSymbol.TryParse(symbol, out _, out _);

    // A symbol of one exact line, abroad or retired: its issuer's documents answer whatever ticker they were cut
    // under, so passages are filtered by document. A retired line's ticker may be on another company's passages.
    public static bool ScopesByDocument(string symbol) =>
        IsVenueSymbol(symbol) || DatedUsSymbol.TryParse(symbol, out _);

    // A bare ticker keeps its US meaning; MIC:TICKER selects the issuer of that exact active, verified
    // venue listing, and TICKER@YYYY-MM-DD the issuer of the one retired US line delisted that day. Callers resolve
    // aliases, suffixes and a year alone first and pass the line's own symbol.
    public static IQueryable<Document> ForListingSymbol(
        this IQueryable<Document> documents,
        string symbol,
        EquiblesFinancialDbContext context
    )
    {
        if (DatedUsSymbol.TryParse(symbol, out var dated))
        {
            var lines = context
                .Set<EquityListing>()
                .Where(DatedUsSymbol.HasOne)
                .Where(line => line.Ticker == dated.Ticker && line.DelistedOn == dated.DelistedOn);
            var departed = lines
                .Where(line => !lines.Any(other => other.Id != line.Id))
                .Select(line => line.Security.EquityIssuerId);
            return documents.Where(document => departed.Contains(document.EquityIssuerId));
        }
        if (!EquityListingSymbol.TryParse(symbol, out var code, out var ticker))
            return documents.ForUsTicker(symbol, context);
        var issuers = context
            .Set<EquityListing>()
            .Where(listing =>
                listing.Active
                && listing.IdentityState == EquityIdentityState.Verified
                && listing.MarketCountryCode != "US"
                && listing.MarketIdentifierCode == code
                && listing.Ticker == ticker
            )
            .Select(listing => listing.Security.EquityIssuerId);
        return documents.Where(document => issuers.Contains(document.EquityIssuerId));
    }

    // An unqualified symbol selects U.S. issuer claims, including recorded co-registrants. A reused ticker never
    // mixes two companies: when a company lists it now, only current claimants answer; a departed company's
    // documents answer only when no company lists it now and exactly one departed company carried it, and two
    // departed claimants select nothing.
    public static IQueryable<Document> ForUsTicker(
        this IQueryable<Document> documents,
        string ticker,
        EquiblesFinancialDbContext context
    )
    {
        var symbol = TickerNormalizer.NormalizeListed(ticker);
        if (symbol == null)
            return documents.Where(document => false);
        // Resolve the small issuer set first. A correlated OR on each document can scan the corpus
        // in filing-date order before finding a ticker, exhausting both list and search budgets. A claim is
        // an issuer's main US line, whichever listing presents it, or a directory or reference listing; Current is whether it trades.
        var claims = context
            .Set<EquityIssuerPresentation>()
            .Where(presentation =>
                presentation.Listing.MarketCountryCode == "US"
                && presentation.Listing.Ticker == symbol
            )
            .Select(presentation => new
            {
                IssuerId = presentation.EquityIssuerId,
                Current = presentation.Listing.Active,
            })
            .Concat(
                context
                    .Set<EquityIssuerPresentation>()
                    .Where(presentation =>
                        presentation.Listing.MarketCountryCode != null
                        && presentation.Listing.MarketCountryCode != "US"
                        && presentation.PreviousListing.MarketCountryCode == "US"
                        && presentation.PreviousListing.Ticker == symbol
                    )
                    .Select(presentation => new
                    {
                        IssuerId = presentation.EquityIssuerId,
                        Current = presentation.PreviousListing.Active,
                    })
            )
            .Concat(
                context
                    .Set<EquityListing>()
                    .Where(listing =>
                        listing.MarketCountryCode == "US"
                        && (listing.IsDirectoryListed || listing.IsReferenceListed)
                        && listing.Ticker == symbol
                    )
                    .Select(listing => new
                    {
                        IssuerId = listing.Security.EquityIssuerId,
                        Current = listing.Active,
                    })
            );
        var current = claims.Where(claim => claim.Current).Select(claim => claim.IssuerId);
        var departed = claims.Where(claim => !claim.Current).Select(claim => claim.IssuerId);
        var issuers = current.Union(
            departed.Where(issuerId => !current.Any() && !departed.Any(other => other != issuerId))
        );
        return documents.Where(document => issuers.Contains(document.EquityIssuerId));
    }
}
