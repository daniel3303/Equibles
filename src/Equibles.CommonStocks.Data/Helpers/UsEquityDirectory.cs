using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;

namespace Equibles.CommonStocks.Data.Helpers;

// SEC and U.S. reference directories describe U.S. listings, including foreign issuers.
// Callers load the issuer's security/listing graph and serialize changes under its write lock.
public static class UsEquityDirectory
{
    /// <summary>
    /// The US line these directories name as the company's main one: the line that presents it, or the silent one its home
    /// listing stands in for (<see cref="StoodInFor"/>). A company with neither answers with whatever presents it.
    /// Every read that means the US line goes through here, in memory and inside queries alike; only a read that shows how
    /// the company is presented uses the presentation itself. To find a company by its main US ticker, start from the
    /// listing rows (<c>GetCurrentUsMainLines</c>): SQL cannot seek an index through the choice this makes.
    /// </summary>
    [ExpandInQueries(nameof(MainLineInQueries))]
    public static EquityListing MainLine(EquityIssuer issuer) =>
        StoodInFor(issuer) ?? issuer?.Presentation?.Listing;

    public static Expression<Func<EquityIssuer, EquityListing>> MainLineInQueries { get; } =
        issuer =>
            issuer.Presentation.Listing.MarketCountryCode != null
            && issuer.Presentation.Listing.MarketCountryCode != "US"
            && issuer.Presentation.PreviousListing.MarketCountryCode == "US"
                ? issuer.Presentation.PreviousListing
                : issuer.Presentation.Listing;

    /// <summary>Whether a US listing is its company's <see cref="MainLine"/>.</summary>
    [ExpandInQueries(nameof(IsMainUsLineInQueries))]
    public static bool IsMainUsLine(EquityListing listing) =>
        listing?.MarketCountryCode == "US" && MainLine(listing.Security?.Issuer)?.Id == listing.Id;

    // The previous line counts only behind a listing outside the US: a company that moved from one US line to another also
    // keeps the line it left as the previous one, and has one main line all the same.
    public static Expression<Func<EquityListing, bool>> IsMainUsLineInQueries { get; } =
        listing =>
            listing.MarketCountryCode == "US"
            && (
                listing.Presentation != null
                || listing.Security.Issuer.Presentation.PreviousEquityListingId == listing.Id
                    && listing.Security.Issuer.Presentation.Listing.MarketCountryCode != null
                    && listing.Security.Issuer.Presentation.Listing.MarketCountryCode != "US"
            );

    /// <summary>
    /// Whether the registrant's US lines can be separate funds, so one of them never stands for another. A series can leave
    /// the market before its own listing ever acquires a reference flag, so SEC's issuer type or two US reference listings
    /// establish it even when neither line in question carries one.
    /// </summary>
    [ExpandInQueries(nameof(IsFundRegistrantInQueries))]
    public static bool IsFundRegistrant(EquityIssuer issuer) =>
        string.Equals(issuer.EntityType, "investment", StringComparison.OrdinalIgnoreCase)
        || issuer
            .Securities.SelectMany(security => security.Listings)
            .Where(listing => listing.MarketCountryCode == "US" && listing.IsReferenceListed)
            .Skip(1)
            .Any();

    public static Expression<Func<EquityIssuer, bool>> IsFundRegistrantInQueries { get; } =
        issuer =>
            issuer.EntityType != null && issuer.EntityType.ToLower() == "investment"
            || issuer
                .Securities.SelectMany(security => security.Listings)
                .Count(listing => listing.MarketCountryCode == "US" && listing.IsReferenceListed)
                > 1;

    /// <summary>
    /// The company's stored market cap where it is in dollars, or zero, which reads as unknown. A stored cap is a bare number
    /// in the currency of the presented listing, so a reader that means dollars asks here.
    /// </summary>
    [ExpandInQueries(nameof(DollarMarketCapitalizationInQueries))]
    public static double DollarMarketCapitalization(EquityIssuer issuer) =>
        issuer?.Presentation?.Listing is { Security: { } security } presented
        && CurrencyOf(presented) == "USD"
            ? security.MarketCapitalization
            : 0;

    public static Expression<
        Func<EquityIssuer, double>
    > DollarMarketCapitalizationInQueries { get; } =
        issuer =>
            issuer.Presentation.Listing.TradingCurrency == "USD"
            || issuer.Presentation.Listing.MarketCountryCode == "US"
                && issuer.Presentation.Listing.TradingCurrency == null
                ? issuer.Presentation.Listing.Security.MarketCapitalization
                : 0;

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
            issuer.Presentation.SilentUsMovedOn = null;
        }
        Present(issuer, listing);
        return listing;
    }

    /// <summary>
    /// Presents the company by <paramref name="listing"/>. Every change of the presented line goes through here: a stored
    /// market cap is a bare number in the currency of the line that presented its share, so a line of the same share in
    /// another currency, or an unstated one, drops it until whoever owns that line's figures states it again. The share
    /// count has no currency and stays.
    /// </summary>
    public static void Present(EquityIssuer issuer, EquityListing listing)
    {
        var lines = issuer.Securities.SelectMany(security =>
            security.Listings.Select(line => (Security: security, Line: line))
        );
        var presented =
            issuer.Presentation?.Listing
            ?? lines
                .Select(row => row.Line)
                .FirstOrDefault(line => line.Id == issuer.Presentation?.EquityListingId);
        var security = lines
            .Where(row => ReferenceEquals(row.Line, listing))
            .Select(row => row.Security)
            .FirstOrDefault();
        if (
            presented != null
            && security != null
            && !ReferenceEquals(presented, listing)
            && lines.Any(row =>
                ReferenceEquals(row.Line, presented) && ReferenceEquals(row.Security, security)
            )
            && (
                CurrencyOf(presented) is not { } left
                || !string.Equals(left, CurrencyOf(listing), StringComparison.Ordinal)
            )
        )
            security.MarketCapitalization = 0;
        issuer.Presentation ??= new EquityIssuerPresentation
        {
            Issuer = issuer,
            EquityIssuerId = issuer.Id,
        };
        issuer.Presentation.Listing = listing;
        issuer.Presentation.EquityListingId = listing.Id;
    }

    // A US line trades in dollars and mostly states no currency.
    private static string CurrencyOf(EquityListing listing) =>
        listing.TradingCurrency ?? (listing.MarketCountryCode == "US" ? "USD" : null);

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
