using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories.Extensions;

/// <summary>
/// Turns the symbol a caller typed into an issuer and, for a listing outside the US, the exact venue
/// listing it names. A bare ticker keeps its US meaning, so AIR stays the US filer and only XPAR:AIR
/// reaches Euronext Paris.
/// </summary>
public static class ListingSymbolResolutionExtensions
{
    private const int MaxNamedVenueSpellings = 3;
    private const int MaxVenueCandidates = 25;

    /// <summary>
    /// A bare ticker resolves as <see cref="CommonStockRepositoryExtensions.ResolveByTicker"/> with no
    /// venue, and <c>MIC:TICKER</c> names one active, verified venue listing.
    /// </summary>
    public static async Task<(
        EquityIssuer Stock,
        EquityListing Venue,
        string Error
    )> ResolveListing(this EquityIssuerRepository repository, string symbol)
    {
        if (EquityListingSymbol.TryParse(symbol, out var code, out var ticker))
        {
            var typed = symbol.Trim();
            var exact = await repository.FindVenueListing(typed, [code], ticker);
            // A caller often writes a market's operating code (XMIL) or its main segment for a share stored
            // under another segment, so a code nobody claims the ticker on reads the market's other regular
            // lines. A refused claim on the typed code, or an extended-session code, never falls through.
            var market = EquityMarketCatalog.ByCallerVenueCode(code);
            var siblings =
                market == null || market.IsExtendedSession(code)
                    ? []
                    : market.RegularLineCodes.Where(other => other != code).ToArray();
            if (exact.Claimed || siblings.Length == 0)
                return (exact.Stock, exact.Venue, exact.Error);
            return await repository.ResolveVenueListing(typed, siblings, ticker);
        }

        var (stock, error) = await repository.ResolveByTicker(symbol);
        return stock != null
            ? (stock, null, null)
            : await repository.ResolveSuffixAfterUsMiss(symbol, error);
    }

    /// <summary>
    /// Reads a provider suffix (<c>MC.PA</c>) for a caller whose own US lookup of <paramref name="symbol"/>
    /// returned <paramref name="usError"/>; only a plain miss tries it, so an ambiguous US claim stays an error.
    /// </summary>
    public static async Task<(
        EquityIssuer Stock,
        EquityListing Venue,
        string Error
    )> ResolveSuffixAfterUsMiss(
        this EquityIssuerRepository repository,
        string symbol,
        string usError
    )
    {
        if (
            usError != CommonStockRepositoryExtensions.NotFound(symbol)
            || !TrySplitSuffix(symbol, out var codes, out var suffixed)
        )
            return (null, null, usError);
        var venue = await repository.ResolveVenueListing(symbol.Trim(), codes, suffixed);
        return venue.Stock != null ? venue : (null, null, usError);
    }

    /// <summary>
    /// <paramref name="usError"/>, the reply to a bare ticker whose US lookup plainly missed, followed by the
    /// MIC:TICKER spellings that read it outside the US (SXR8 as XETR:SXR8), so a caller retries instead of
    /// taking the ticker as uncovered. Any other error, or a venue symbol, passes through unchanged.
    /// </summary>
    public static async Task<string> NameVenueSpellingsAfterUsMiss(
        this EquityIssuerRepository repository,
        string symbol,
        string usError
    )
    {
        if (usError != CommonStockRepositoryExtensions.NotFound(symbol))
            return usError;
        var (venues, more) = await repository.FindVenuesForBareTicker(symbol);
        return NameVenueSpellings(usError, symbol, venues, more);
    }

    /// <summary>
    /// The verified listings outside the US that a bare ticker names, each one its own MIC:TICKER spelling answers,
    /// issuers' main lines first; <paramref name="covers"/> keeps only the listings a reader serves, and More says
    /// further served listings use the ticker. A venue symbol, or a blank one, finds none.
    /// </summary>
    public static async Task<(
        IReadOnlyList<BareTickerVenue> Venues,
        bool More
    )> FindVenuesForBareTicker(
        this EquityIssuerRepository repository,
        string symbol,
        Func<EquityListing, Task<bool>> covers = null
    )
    {
        if (string.IsNullOrWhiteSpace(symbol) || EquityListingSymbol.TryParse(symbol, out _, out _))
            return ([], false);
        string[] spellings =
        [
            .. new[] { symbol.Trim().ToUpperInvariant(), TickerNormalizer.NormalizeListed(symbol) }
                .Where(spelling => spelling != null)
                .Distinct(StringComparer.Ordinal),
        ];
        var candidates = await repository
            .GetAll()
            .SelectMany(issuer =>
                issuer.Securities.SelectMany(security =>
                    security.Listings.Select(listing => new
                    {
                        Listing = listing,
                        IssuerName = issuer.Name,
                        Main = issuer.Presentation.EquityListingId == listing.Id,
                    })
                )
            )
            .Where(candidate =>
                candidate.Listing.Active
                && candidate.Listing.MarketCountryCode != "US"
                && candidate.Listing.IdentityState == EquityIdentityState.Verified
                && spellings.Contains(candidate.Listing.Ticker)
            )
            .OrderByDescending(candidate => candidate.Main)
            .ThenBy(candidate => candidate.Listing.MarketIdentifierCode)
            .Take(MaxVenueCandidates)
            .ToListAsync();

        // An after-hours line repeats its share's ticker, and a spelling whose own read lands elsewhere would miss. The
        // reader's filter runs before the cap, so a served listing past unserved ones is still named.
        var venues = new List<BareTickerVenue>();
        var more = false;
        foreach (
            var candidate in candidates.Where(candidate =>
                EquityMarketCatalog
                    .ByMarketIdentifierCode(candidate.Listing.MarketIdentifierCode)
                    ?.IsExtendedSession(candidate.Listing.MarketIdentifierCode) != true
            )
        )
        {
            var served = covers == null || await covers(candidate.Listing);
            if (!served)
                continue;
            if (venues.Count == MaxNamedVenueSpellings)
            {
                more = true;
                break;
            }
            var spelling = EquityListingSymbol.Display(candidate.Listing);
            var (_, venue, _) = await repository.ResolveListing(spelling);
            if (venue?.Id == candidate.Listing.Id)
                venues.Add(new BareTickerVenue(spelling, candidate.IssuerName, candidate.Listing));
        }
        return (venues, more);
    }

    /// <summary>
    /// <paramref name="reply"/> followed by the venue spellings <see cref="FindVenuesForBareTicker"/> found for
    /// <paramref name="symbol"/>, each beside its company; with none found the reply is unchanged.
    /// </summary>
    public static string NameVenueSpellings(
        string reply,
        string symbol,
        IReadOnlyList<BareTickerVenue> venues,
        bool more
    ) =>
        venues.Count == 0
            ? reply
            : $"{reply} A bare ticker reads US listings; outside the US '{symbol.Trim()}' is listed as "
                + string.Join(", ", venues.Select(venue => $"{venue.Symbol} ({venue.IssuerName})"))
                + (more ? ", among others" : "")
                + ". Pass the MIC:TICKER spelling of the one you mean.";

    /// <summary>
    /// <see cref="CommonStockRepositoryExtensions.ResolveByTickerIncludingDelisted"/> that also accepts
    /// a venue symbol, for readers keyed by the issuer alone (financial statements and facts).
    /// </summary>
    public static async Task<(EquityIssuer Stock, string Error)> ResolveIssuerIncludingDelisted(
        this EquityIssuerRepository repository,
        string symbol
    )
    {
        if (EquityListingSymbol.TryParse(symbol, out _, out _))
        {
            var (venueStock, _, venueError) = await repository.ResolveListing(symbol);
            return (venueStock, venueError);
        }

        var (stock, error) = await repository.ResolveByTickerIncludingDelisted(symbol);
        if (stock != null)
            return (stock, null);
        var suffixed = await repository.ResolveSuffixAfterUsMiss(symbol, error);
        return (suffixed.Stock, suffixed.Error);
    }

    private static async Task<(
        EquityIssuer Stock,
        EquityListing Venue,
        string Error
    )> ResolveVenueListing(
        this EquityIssuerRepository repository,
        string symbol,
        string[] codes,
        string ticker
    )
    {
        var found = await repository.FindVenueListing(symbol, codes, ticker);
        return (found.Stock, found.Venue, found.Error);
    }

    // Claimed tells a ticker somebody holds on these codes (answered, refused or ambiguous) from one nobody holds.
    private static async Task<(
        EquityIssuer Stock,
        EquityListing Venue,
        string Error,
        bool Claimed
    )> FindVenueListing(
        this EquityIssuerRepository repository,
        string symbol,
        string[] codes,
        string ticker
    )
    {
        var listings = repository
            .GetAll()
            .SelectMany(issuer => issuer.Securities.SelectMany(security => security.Listings))
            .Where(listing => listing.Active && codes.Contains(listing.MarketIdentifierCode));

        foreach (var spelling in VenueSpellings(codes, ticker))
        {
            var claims = await listings
                .Where(listing => listing.Ticker == spelling)
                .Take(2)
                .ToListAsync();
            // A current claim shadows an alias even when conflicting claims make it ambiguous.
            if (claims.Count == 0)
                claims = await listings
                    .Where(listing =>
                        listing.IdentityState == EquityIdentityState.Verified
                        && listing.TickerAliases.Any(alias => alias.Ticker == spelling)
                    )
                    .Take(2)
                    .ToListAsync();
            if (claims.Count > 1)
                return (null, null, $"Listing '{symbol}' is ambiguous.", true);
            if (claims.Count == 1)
                return
                    claims[0].IdentityState == EquityIdentityState.Verified
                    && claims[0].MarketCountryCode != "US"
                    ? (claims[0].Security.Issuer, claims[0], null, true)
                    : (null, null, VenueNotFound(symbol), true);
        }
        return (null, null, VenueNotFound(symbol), false);
    }

    // The spellings a venue stores for what a caller typed: the directory writes a class separator as a
    // hyphen and drops London's trailing dot, and a numeric market pads its codes to a fixed width.
    private static IEnumerable<string> VenueSpellings(string[] codes, string ticker)
    {
        var tokens = ticker.TrimEnd('.').Split([' ', '.', '-'], StringSplitOptions.None);
        var directory = tokens.Any(token => token.Length == 0)
            ? null
            : TickerNormalizer.NormalizeListed(string.Join('-', tokens));
        var width = codes
            .Select(code => EquityMarketCatalog.ByMarketIdentifierCode(code)?.NumericTickerWidth)
            .FirstOrDefault(candidate => candidate != null);
        var padded =
            width != null && ticker.Length < width && ticker.All(char.IsAsciiDigit)
                ? ticker.PadLeft(width.Value, '0')
                : null;

        return new[] { ticker, directory, padded }
            .Where(spelling => spelling != null)
            .Distinct(StringComparer.Ordinal);
    }

    private static bool TrySplitSuffix(string symbol, out string[] codes, out string ticker)
    {
        codes = null;
        ticker = null;
        var trimmed = symbol?.Trim();
        var dot = trimmed?.LastIndexOf('.') ?? -1;
        if (dot <= 0)
            return false;

        var suffix = trimmed[dot..];
        codes = EquityMarketCatalog
            .All.Where(market =>
                string.Equals(market.YahooSuffix, suffix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(market.CallerSuffix, suffix, StringComparison.OrdinalIgnoreCase)
            )
            .SelectMany(market => market.MarketIdentifierCodes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        ticker = TickerNormalizer.NormalizeListed(trimmed[..dot]);
        return codes.Length > 0 && ticker != null;
    }

    private static string VenueNotFound(string symbol) =>
        $"Listing '{symbol}' not found. Use a bare ticker for a US listing, or MIC:TICKER "
        + "(for example XPAR:AIR or XLON:BP) for a listing on another exchange.";
}
