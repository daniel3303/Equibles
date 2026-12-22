using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Data.Helpers;

// SEC and U.S. reference directories describe U.S. listings, including foreign issuers.
// Callers load the issuer's security/listing graph and serialize changes under its write lock.
public static class UsEquityDirectory
{
    /// <summary>
    /// The US line these directories name as the company's main one: the line that presents it, or the silent one its home
    /// listing stands in for (<see cref="StoodInFor"/>). A company with neither answers with whatever presents it.
    /// </summary>
    public static EquityListing MainLine(EquityIssuer issuer) =>
        StoodInFor(issuer) ?? issuer?.Presentation?.Listing;

    /// <summary>
    /// The US line a company's home listing presents it in place of, or null when no home listing stands in for one: a
    /// presentation outside the US whose previous line is a US one.
    /// </summary>
    public static EquityListing StoodInFor(EquityIssuer issuer)
    {
        var presentation = issuer?.Presentation;
        if (presentation?.Listing?.MarketCountryCode is null or "US")
            return null;
        var previous = presentation.PreviousEquityListingId is { } id
            ? issuer
                .Securities.SelectMany(security => security.Listings)
                .FirstOrDefault(listing => listing.Id == id)
                ?? presentation.PreviousListing
            : presentation.PreviousListing;
        return previous?.MarketCountryCode == "US" ? previous : null;
    }

    /// <summary>
    /// Names the company's main US line and returns it. The line presents the company, except where a listed, verified home
    /// listing stands in for a silent US line: only the presentation rule hands that company back, so the new line
    /// takes the silent one's place.
    /// </summary>
    public static EquityListing SelectPrimary(EquityIssuer issuer, string ticker)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        var listing = GetOrAddListing(issuer, ticker);
        if (StoodInFor(issuer) != null)
        {
            var standsIn =
                issuer.Presentation.Listing is
                {
                    Active: true,
                    IsDirectoryListed: true,
                    IdentityState: EquityIdentityState.Verified
                };
            issuer.Presentation.PreviousListing = standsIn ? listing : null;
            issuer.Presentation.PreviousEquityListingId = standsIn ? listing.Id : null;
            if (standsIn)
                return listing;
        }
        issuer.Presentation ??= new EquityIssuerPresentation
        {
            Issuer = issuer,
            EquityIssuerId = issuer.Id,
        };
        issuer.Presentation.Listing = listing;
        issuer.Presentation.EquityListingId = listing.Id;
        return listing;
    }

    public static EquityListing GetOrAddListing(EquityIssuer issuer, string ticker)
    {
        if (string.IsNullOrWhiteSpace(ticker))
            throw new ArgumentException(
                "A source-stated listing symbol is required.",
                nameof(ticker)
            );
        var matches = issuer
            .Securities.SelectMany(security => security.Listings)
            .Where(listing => listing.MarketCountryCode == "US" && listing.Ticker == ticker)
            .Take(2)
            .ToList();
        if (matches.Count > 1)
            throw new InvalidOperationException(
                "The source symbol identifies more than one U.S. listing."
            );
        if (matches.Count == 1)
            return matches[0];
        var security = new EquitySecurity { Issuer = issuer, EquityIssuerId = issuer.Id };
        var created = new EquityListing
        {
            Security = security,
            EquitySecurityId = security.Id,
            Ticker = ticker,
            MarketCountryCode = "US",
        };
        security.Listings.Add(created);
        issuer.Securities.Add(security);
        return created;
    }

    public static void ReplaceDirectorySymbols(
        EquityIssuer issuer,
        string primaryTicker,
        IEnumerable<string> secondaryTickers,
        bool activate = false
    )
    {
        var symbols = secondaryTickers.Append(primaryTicker).ToHashSet(StringComparer.Ordinal);
        foreach (var ticker in symbols)
            GetOrAddListing(issuer, ticker);
        foreach (
            var listing in issuer
                .Securities.SelectMany(security => security.Listings)
                .Where(listing => listing.MarketCountryCode == "US")
        )
        {
            listing.IsDirectoryListed = symbols.Contains(listing.Ticker);
            if (listing.IsDirectoryListed && activate)
            {
                listing.Active = true;
                listing.DelistedOn = null;
            }
            else if (!listing.IsDirectoryListed && !listing.IsReferenceListed)
                listing.Active = false;
        }
        SelectPrimary(issuer, primaryTicker);
    }

    public static void ReplaceReferenceSymbols(EquityIssuer issuer, IEnumerable<string> tickers)
    {
        var symbols = tickers.ToHashSet(StringComparer.Ordinal);
        foreach (var ticker in symbols)
            GetOrAddListing(issuer, ticker);
        foreach (
            var listing in issuer
                .Securities.SelectMany(security => security.Listings)
                .Where(listing => listing.MarketCountryCode == "US")
        )
        {
            listing.IsReferenceListed = symbols.Contains(listing.Ticker);
        }
    }
}
