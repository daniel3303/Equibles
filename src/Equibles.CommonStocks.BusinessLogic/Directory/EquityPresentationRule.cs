using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

/// <summary>
/// Which listing presents a company. The first directory row seen sets it, and it moves only off a line that cannot
/// present the company: a withdrawn or unverified non-US line of a company with no CIK (the SEC sync owns the
/// presentation of a company with one), an extended-session line, which gives way to a regular line of its own share,
/// or a line quoted outside its market's currency (Eiffage's dollar line in Paris, Konami's yen line in London), which
/// gives way to a line of its share quoted in its own market's currency, in the same country or the share's ISIN
/// country. Any other healthy line is never displaced, so a working company keeps its page.
/// </summary>
public static class EquityPresentationRule
{
    /// <summary>
    /// A line that can present a company: active, still in its directory, verified, a company share rather than an
    /// exchange-traded product, and on a regular session.
    /// </summary>
    public static bool IsEligible(
        EquitySecurity security,
        EquityListing listing,
        IReadOnlyCollection<string> extendedSessionCodes
    ) =>
        IsHealthy(listing)
        && security.SecurityType
            is not (EquitySecurityKind.ExchangeTradedFund or EquitySecurityKind.ExchangeTradedNote)
        && !extendedSessionCodes.Contains(listing.MarketIdentifierCode, StringComparer.Ordinal);

    /// <summary>Active, directory-listed and verified: the live directory shows a company presented by it.</summary>
    public static bool IsHealthy(EquityListing listing) =>
        listing
            is {
                Active: true,
                IsDirectoryListed: true,
                IdentityState: EquityIdentityState.Verified
            };

    /// <summary>Moves each company the rule gives a replacement line, and returns how many moved.</summary>
    public static int Apply(
        IEnumerable<EquityIssuer> issuers,
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies
    )
    {
        var moves = issuers
            .Select(issuer =>
                (Issuer: issuer, Line: Replacement(issuer, extendedSessionCodes, marketCurrencies))
            )
            .Where(move => move.Line != null)
            .ToList();
        foreach (var (issuer, line) in moves)
            issuer.Presentation.Listing = line;
        return moves.Count;
    }

    /// <summary>
    /// The listing that replaces the issuer's presented one, or null to keep it. Among several, the presented line's
    /// own share wins, then a line on its ISIN's home market, then one quoted in its market's currency, then the
    /// earliest admitted, then MIC and ticker: the answer never moves with a day's trading.
    /// <paramref name="marketCurrencies"/> maps each catalog venue code to its market's currency.
    /// </summary>
    public static EquityListing Replacement(
        EquityIssuer issuer,
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies
    )
    {
        var lines = issuer
            .Securities.SelectMany(security =>
                security.Listings.Select(listing => (Security: security, Listing: listing))
            )
            .ToList();
        var presented = issuer.Presentation?.Listing;
        if (presented == null && issuer.Presentation != null)
            presented = lines
                .Select(line => line.Listing)
                .FirstOrDefault(listing => listing.Id == issuer.Presentation.EquityListingId);
        if (presented?.MarketCountryCode is null or "US")
            return null;
        var presentedSecurity = lines
            .Where(line => ReferenceEquals(line.Listing, presented))
            .Select(line => line.Security)
            .FirstOrDefault();
        IEnumerable<(EquitySecurity Security, EquityListing Listing)> candidates;
        if (!IsHealthy(presented))
        {
            if (issuer.Cik != null)
                return null;
            candidates = lines;
        }
        else if (
            extendedSessionCodes.Contains(presented.MarketIdentifierCode, StringComparer.Ordinal)
        )
            candidates = lines.Where(line => ReferenceEquals(line.Security, presentedSecurity));
        else if (IsQuotedInMarketCurrency(presented, marketCurrencies) == false)
            candidates = lines.Where(line =>
                ReferenceEquals(line.Security, presentedSecurity)
                && (
                    line.Listing.MarketCountryCode == presented.MarketCountryCode
                    || InIsinCountry(line.Security, line.Listing)
                )
                && IsQuotedInMarketCurrency(line.Listing, marketCurrencies) == true
            );
        else
            return null;
        return candidates
            .Where(line =>
                !ReferenceEquals(line.Listing, presented)
                && IsEligible(line.Security, line.Listing, extendedSessionCodes)
            )
            .OrderByDescending(line => ReferenceEquals(line.Security, presentedSecurity))
            .ThenByDescending(line => InIsinCountry(line.Security, line.Listing))
            .ThenByDescending(line =>
                IsQuotedInMarketCurrency(line.Listing, marketCurrencies) == true
            )
            .ThenBy(line => line.Listing.ListedOn ?? DateOnly.MaxValue)
            .ThenBy(line => line.Listing.MarketIdentifierCode, StringComparer.Ordinal)
            .ThenBy(line => line.Listing.Ticker, StringComparer.Ordinal)
            .Select(line => line.Listing)
            .FirstOrDefault();
    }

    private static bool InIsinCountry(EquitySecurity security, EquityListing listing) =>
        security.Isin is { Length: >= 2 } isin
        && string.Equals(isin[..2], listing.MarketCountryCode, StringComparison.Ordinal);

    // Whether the line trades in its market's currency; null when the catalog does not know its venue or it states no
    // currency, which never moves a company.
    private static bool? IsQuotedInMarketCurrency(
        EquityListing listing,
        IReadOnlyDictionary<string, string> marketCurrencies
    ) =>
        listing.MarketIdentifierCode != null
        && listing.TradingCurrency != null
        && marketCurrencies.TryGetValue(listing.MarketIdentifierCode, out var currency)
            ? string.Equals(listing.TradingCurrency, currency, StringComparison.Ordinal)
            : null;
}
