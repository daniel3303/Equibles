using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>
/// Whether a listing trades on its share's home market, judged by the ISIN's issuing country (ISO 6166): the market's own
/// country; any market of the European Economic Area for an EEA ISIN, since one passport admits a company to every EEA
/// market (argenx in Brussels, ArcelorMittal in Amsterdam); and any market for a company incorporated in an offshore
/// jurisdiction where companies do not list at home (CVC's Jersey share in Amsterdam, Cayman companies in Hong Kong). A
/// Canadian line, whose venues state no ISIN, is home for a company incorporated in Canada.
/// </summary>
public static class EquityHomeMarket
{
    /// <summary>The European Economic Area: the 27 EU members plus Iceland, Liechtenstein and Norway.</summary>
    public static readonly string[] EuropeanEconomicArea =
    [
        "AT",
        "BE",
        "BG",
        "CY",
        "CZ",
        "DE",
        "DK",
        "EE",
        "ES",
        "FI",
        "FR",
        "GR",
        "HR",
        "HU",
        "IE",
        "IT",
        "LT",
        "LU",
        "LV",
        "MT",
        "NL",
        "PL",
        "PT",
        "RO",
        "SE",
        "SI",
        "SK",
        "IS",
        "LI",
        "NO",
    ];

    /// <summary>
    /// Offshore jurisdictions whose companies list their shares abroad (owner, 12-07): the Crown Dependencies, the island
    /// territories used for incorporation, and the Marshall Islands' shipping register.
    /// </summary>
    public static readonly string[] OffshoreJurisdictions =
    [
        "JE",
        "GG",
        "IM",
        "KY",
        "BM",
        "VG",
        "MH",
    ];

    /// <summary>Whether a share with this ISIN trades at home on a market of this country.</summary>
    public static bool IsHome(string isin, string marketCountryCode)
    {
        if (isin is not { Length: >= 2 } || marketCountryCode == null)
            return false;
        var issuing = isin[..2];
        return issuing == marketCountryCode
            || (
                EuropeanEconomicArea.Contains(issuing)
                && EuropeanEconomicArea.Contains(marketCountryCode)
            )
            || OffshoreJurisdictions.Contains(issuing);
    }

    /// <summary>
    /// <see cref="IsHome"/> as a query predicate over a listing, with the Canadian rule for a line whose security states no
    /// ISIN: the same answer in memory and in SQL. A second line (<see cref="EquityListing.IsSecondLine"/>) is home nowhere,
    /// whatever country issued the ISIN: a German open-market quote of an Irish company listed in New York is not its home.
    /// </summary>
    public static Expression<Func<EquityListing, bool>> HomeListing()
    {
        var eea = EuropeanEconomicArea;
        var offshore = OffshoreJurisdictions;
        var canada = EdgarStateCodes.CanadaCodes.ToArray();
        return listing =>
            !listing.IsSecondLine
            && (
                listing.Security.Isin != null
                    ? listing.MarketCountryCode != null
                        && (
                            listing.Security.Isin.Substring(0, 2) == listing.MarketCountryCode
                            || (
                                eea.Contains(listing.Security.Isin.Substring(0, 2))
                                && eea.Contains(listing.MarketCountryCode)
                            )
                            || offshore.Contains(listing.Security.Isin.Substring(0, 2))
                        )
                    : listing.MarketCountryCode == "CA"
                        && canada.Contains(listing.Security.Issuer.StateOfIncorporation)
            );
    }
}
