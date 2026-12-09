using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

/// <summary>
/// Which listing presents a company. The first directory row seen sets it, and it moves only off a line that cannot
/// present the company: a withdrawn or unverified non-US line of a company with no CIK (the SEC sync owns the
/// presentation of a company with one), or an extended-session line, which gives way to a regular line of its own
/// share. A healthy line is never displaced, so a working company keeps its page.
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
        IReadOnlyCollection<string> extendedSessionCodes
    )
    {
        var moves = issuers
            .Select(issuer => (Issuer: issuer, Line: Replacement(issuer, extendedSessionCodes)))
            .Where(move => move.Line != null)
            .ToList();
        foreach (var (issuer, line) in moves)
            issuer.Presentation.Listing = line;
        return moves.Count;
    }

    /// <summary>
    /// The listing that replaces the issuer's presented one, or null to keep it. Among several, the presented line's
    /// own share wins, then a line on its ISIN's own country's market, then one on another market that is home to the share
    /// (<see cref="EquityHomeMarket"/>), then the earliest admitted, then MIC and ticker: the answer never moves with a
    /// day's trading.
    /// </summary>
    public static EquityListing Replacement(
        EquityIssuer issuer,
        IReadOnlyCollection<string> extendedSessionCodes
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
        else
            return null;
        return candidates
            .Where(line =>
                !ReferenceEquals(line.Listing, presented)
                && IsEligible(line.Security, line.Listing, extendedSessionCodes)
            )
            .OrderByDescending(line => ReferenceEquals(line.Security, presentedSecurity))
            .ThenByDescending(line =>
                line.Security.Isin is { Length: >= 2 } isin
                && string.Equals(
                    isin[..2],
                    line.Listing.MarketCountryCode,
                    StringComparison.Ordinal
                )
            )
            .ThenByDescending(line =>
                EquityHomeMarket.IsHome(line.Security.Isin, line.Listing.MarketCountryCode)
            )
            .ThenBy(line => line.Listing.ListedOn ?? DateOnly.MaxValue)
            .ThenBy(line => line.Listing.MarketIdentifierCode, StringComparer.Ordinal)
            .ThenBy(line => line.Listing.Ticker, StringComparer.Ordinal)
            .Select(line => line.Listing)
            .FirstOrDefault();
    }
}
