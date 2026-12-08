using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Models;

namespace Equibles.CommonStocks.Repositories.Extensions;

public static class EquityHomeLineQueries
{
    /// <summary>
    /// The active, directory-listed, verified non-US lines that can stand for each company at home. A line in its
    /// security's ISIN country is home (Canada by SEC incorporation, since Canadian venues state no ISIN). A company
    /// incorporated where it does not trade (a Jersey company listed only in Amsterdam) is home on a line of a security
    /// numbered outside the US, which a directory admits only as the share's own listing; a US-numbered security's line
    /// abroad is a foreign quote. Readers take an in-country line first.
    /// </summary>
    public static IQueryable<EquityHomeLine> HomeLines(this IQueryable<EquityIssuer> issuers)
    {
        var canadaCodes = EdgarStateCodes.CanadaCodes.ToArray();
        return issuers.SelectMany(issuer =>
            issuer
                .Securities.SelectMany(security => security.Listings)
                .Where(listing =>
                    listing.MarketCountryCode != "US"
                    && listing.Active
                    && listing.IsDirectoryListed
                    && listing.IdentityState == EquityIdentityState.Verified
                    && (
                        listing.Security.Isin != null
                            ? listing.Security.Isin.Substring(0, 2) != "US"
                            : listing.MarketCountryCode == "CA"
                                && canadaCodes.Contains(issuer.StateOfIncorporation)
                    )
                )
                .Select(listing => new EquityHomeLine
                {
                    Issuer = issuer,
                    Listing = listing,
                    InHomeCountry =
                        listing.Security.Isin == null
                        || listing.Security.Isin.Substring(0, 2) == listing.MarketCountryCode,
                })
        );
    }
}
