using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories.Extensions;

/// <summary>
/// Turns the symbol a caller typed into an issuer and, for a listing outside the US, the exact venue
/// listing it names. A bare ticker keeps its US meaning, so AIR stays the US filer and only XPAR:AIR
/// reaches Euronext Paris; one no US listing holds may name a US over-the-counter line (RHHBY). <see cref="ResolveListing"/> names active lines only; a venue line its exchange
/// directory withdrew is read only through <see cref="ResolveListingIncludingRetired"/>, by readers of its
/// stored history, under the rule <see cref="GetReadableRetiredVenueListings"/> states. A symbol whose line a new ISIN
/// replaced resolves to nothing here; <see cref="FindReplacedListing"/> names the line that trades on, for a caller that
/// can say so.
/// </summary>
public static class ListingSymbolResolutionExtensions
{
    private const int MaxNamedVenueSpellings = 3;
    private const int MaxVenueCandidates = 25;

    /// <summary>
    /// A bare ticker resolves as <see cref="CommonStockRepositoryExtensions.ResolveByTicker"/> with no
    /// venue, and <c>MIC:TICKER</c> names one active, verified venue listing.
    /// </summary>
    public static Task<(EquityIssuer Stock, EquityListing Venue, string Error)> ResolveListing(
        this EquityIssuerRepository repository,
        string symbol
    ) => repository.ResolveListing(symbol, crossExchangeHint: true, includeRetired: false);

    /// <summary>
    /// What <see cref="ResolveListing(EquityIssuerRepository, string)"/> names, for a caller that shows no reply on a
    /// miss: it never searches the other exchanges for the spellings that reply would offer.
    /// </summary>
    public static async Task<(EquityIssuer Stock, EquityListing Venue)> FindListing(
        this EquityIssuerRepository repository,
        string symbol
    )
    {
        var (stock, venue, _) = await repository.ResolveListing(
            symbol,
            crossExchangeHint: false,
            includeRetired: false
        );
        return (stock, venue);
    }

    /// <summary>
    /// <see cref="ResolveListing(EquityIssuerRepository, string)"/>, and only when a <c>MIC:TICKER</c> is claimed by no
    /// active line under the same caller spellings and sibling codes, the one readable withdrawn venue line
    /// (<see cref="GetReadableRetiredVenueListings"/>) it names. For readers of stored history alone: a refused or
    /// ambiguous active claim never falls through, and a bare ticker never reaches a withdrawn line.
    /// </summary>
    public static Task<(
        EquityIssuer Stock,
        EquityListing Venue,
        string Error
    )> ResolveListingIncludingRetired(this EquityIssuerRepository repository, string symbol) =>
        repository.ResolveListing(symbol, crossExchangeHint: true, includeRetired: true);

    /// <summary>
    /// Withdrawn venue lines whose stored history may be read: a verified line outside the US, with a venue code,
    /// that no longer trades there and is not an exchange-traded fund or note; no active line on its code holds its
    /// ticker, as a ticker or as a recorded alias; it is the only withdrawn verified line on its code with that
    /// ticker; and its issuer has no active listing anywhere, so a company still trading elsewhere, or a line a
    /// repair took back from a company it never belonged to, stays unreadable.
    /// </summary>
    public static IQueryable<EquityListing> GetReadableRetiredVenueListings(
        this EquityIssuerRepository repository
    )
    {
        var listings = repository.GetListings();
        var aliases = repository.GetListingTickerAliases();
        return listings.Where(listing =>
            !listing.Active
            && listing.MarketCountryCode != "US"
            && listing.MarketIdentifierCode != null
            && listing.IdentityState == EquityIdentityState.Verified
            && !EquityMarketCatalog.CodesAwaitingPrices.Contains(listing.MarketIdentifierCode)
            && listing.Security.SecurityType != EquitySecurityKind.ExchangeTradedFund
            && listing.Security.SecurityType != EquitySecurityKind.ExchangeTradedNote
            && !listings.Any(other =>
                other.Active
                && other.MarketIdentifierCode == listing.MarketIdentifierCode
                && other.Ticker == listing.Ticker
            )
            // Read from the alias rows: OR-ing an alias test into the ticker test above scans every line of the
            // market for each candidate.
            && !aliases.Any(alias =>
                alias.Ticker == listing.Ticker
                && alias.Listing.Active
                && alias.Listing.MarketIdentifierCode == listing.MarketIdentifierCode
            )
            && !listings.Any(other =>
                other.Id != listing.Id
                && !other.Active
                && other.IdentityState == EquityIdentityState.Verified
                && other.MarketIdentifierCode == listing.MarketIdentifierCode
                && other.Ticker == listing.Ticker
            )
            && !listings.Any(other =>
                other.Active && other.Security.EquityIssuerId == listing.Security.EquityIssuerId
            )
        );
    }

    /// <summary>
    /// Like <see cref="EquityListingSymbol.TryParse"/>, plus caller spellings that still name one venue
    /// listing: the five-letter <c>XETRA:</c> spelling of Xetra (<c>XETR</c>) and a space-separated share
    /// class (<c>XCSE:CARL B</c> read as <c>XCSE:CARL-B</c>). Canonical storage parsing stays strict.
    /// </summary>
    public static bool TryParseCallerVenue(string symbol, out string code, out string ticker)
    {
        if (EquityListingSymbol.TryParse(symbol, out code, out ticker))
            return true;

        code = null;
        ticker = null;
        var trimmed = symbol?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        var colon = trimmed.IndexOf(EquityListingSymbol.DisplaySeparator);
        if (colon <= 0 || colon != trimmed.LastIndexOf(EquityListingSymbol.DisplaySeparator))
            return false;

        var rawCode = trimmed[..colon].Trim().ToUpperInvariant();
        if (rawCode == "XETRA")
            rawCode = "XETR";
        else if (rawCode.Length != 4 || !rawCode.All(char.IsAsciiLetterOrDigit))
            return false;

        var tokens = trimmed[(colon + 1)..]
            .Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            return false;

        return EquityListingSymbol.TryParse(
            $"{rawCode}{EquityListingSymbol.DisplaySeparator}{string.Join('-', tokens)}",
            out code,
            out ticker
        );
    }

    // crossExchangeHint is off where nobody reads the reply, and while FindVenuesForBareTicker verifies its own
    // spellings, which would otherwise look the same bare ticker up again from inside its own lookup.
    private static async Task<(
        EquityIssuer Stock,
        EquityListing Venue,
        string Error
    )> ResolveListing(
        this EquityIssuerRepository repository,
        string symbol,
        bool crossExchangeHint,
        bool includeRetired
    )
    {
        if (TryParseCallerVenue(symbol, out var code, out var ticker))
        {
            var typed = symbol.Trim();
            var found = await repository.FindVenueListing(typed, [code], ticker);
            // A caller often writes a market's operating code (XMIL) or its main segment for a share stored
            // under another segment, so a code nobody claims the ticker on reads the market's other regular
            // lines. A refused claim on the typed code, or an extended-session code, never falls through.
            var market = EquityMarketCatalog.ByCallerVenueCode(code);
            var siblings =
                market == null || market.IsExtendedSession(code)
                    ? []
                    : market.RegularLineCodes.Where(other => other != code).ToArray();
            if (!found.Claimed && siblings.Length > 0)
                found = await repository.FindVenueListing(typed, siblings, ticker);
            if (!found.Claimed && includeRetired)
            {
                var retired =
                    await repository.FindReadableRetiredListing([code], ticker)
                    ?? (
                        siblings.Length > 0
                            ? await repository.FindReadableRetiredListing(siblings, ticker)
                            : null
                    );
                if (retired != null)
                    return (retired.Security.Issuer, retired, null);
            }
            if (found.Claimed || !crossExchangeHint)
                return (found.Stock, found.Venue, found.Error);
            return (null, null, await repository.NameOtherExchanges(typed, ticker, found.Error));
        }

        var (stock, error) = await repository.ResolveByTicker(symbol);
        return stock != null
            ? (stock, null, null)
            : await repository.ResolveSuffixAfterUsMiss(symbol, error);
    }

    /// <summary>
    /// Reads a provider suffix (<c>MC.PA</c>), else a bare ticker of a market whose tickers are written bare
    /// (<see cref="EquityMarketCatalog.BareTickerCodes"/>), for a caller whose own US lookup of
    /// <paramref name="symbol"/> returned <paramref name="usError"/>; only a plain miss tries either, so an
    /// ambiguous US claim stays an error.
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
        if (usError != CommonStockRepositoryExtensions.NotFound(symbol))
            return (null, null, usError);
        if (!TrySplitSuffix(symbol, out var codes, out var ticker))
        {
            codes = [.. EquityMarketCatalog.BareTickerCodes];
            ticker = TickerNormalizer.NormalizeListed(symbol);
            if (ticker == null)
                return (null, null, usError);
        }
        var venue = await repository.ResolveVenueListing(symbol.Trim(), codes, ticker);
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
        if (string.IsNullOrWhiteSpace(symbol) || TryParseCallerVenue(symbol, out _, out _))
            return ([], false);
        string[] spellings =
        [
            .. new[] { symbol.Trim().ToUpperInvariant(), TickerNormalizer.NormalizeListed(symbol) }
                .Where(spelling => spelling != null)
                .Distinct(StringComparer.Ordinal),
        ];
        var typedSpelling = spellings[0];
        var listedSpelling = spellings[^1];
        // A numeric market pads its codes to a fixed width (Hong Kong's 700 is stored 00700); a padded spelling
        // counts only on a market of that width, so it is matched with its venue code.
        var digits = symbol.Trim();
        string[] paddedKeys =
        [
            .. digits.All(char.IsAsciiDigit)
                ? EquityMarketCatalog.All.SelectMany(market =>
                    market.NumericTickerWidth is { } width && digits.Length < width
                        ? market.MarketIdentifierCodes.Select(code =>
                            $"{code}:{digits.PadLeft(width, '0')}"
                        )
                        : []
                )
                : [],
        ];
        string[] paddedTickers =
        [
            .. paddedKeys
                .Select(key => key[(key.IndexOf(':') + 1)..])
                .Distinct(StringComparer.Ordinal),
        ];
        var paddedKeySet = paddedKeys.ToHashSet(StringComparer.Ordinal);
        var spellingSet = spellings.ToHashSet(StringComparer.Ordinal);
        string[] lookupTickers =
        [
            .. spellings.Concat(paddedTickers).Distinct(StringComparer.Ordinal),
        ];
        // Two separate indexed queries avoid an OR-with-EXISTS plan that scans EquityListing,
        // and filtering padded venue codes in memory avoids concatenating columns in SQL.
        var byTicker = await repository
            .GetAll()
            .SelectMany(issuer =>
                issuer.Securities.SelectMany(security =>
                    security
                        .Listings.Where(listing =>
                            listing.Active
                            && listing.MarketCountryCode != "US"
                            && listing.IdentityState == EquityIdentityState.Verified
                            && !EquityMarketCatalog.CodesAwaitingPrices.Contains(
                                listing.MarketIdentifierCode
                            )
                            && lookupTickers.Contains(listing.Ticker)
                        )
                        .Select(listing => new
                        {
                            Listing = listing,
                            IssuerName = issuer.Name,
                            Main = issuer.Presentation.EquityListingId == listing.Id,
                        })
                )
            )
            .OrderByDescending(candidate => candidate.Main)
            .ThenBy(candidate => candidate.Listing.MarketIdentifierCode)
            .Take(MaxVenueCandidates)
            .ToListAsync();
        var byAlias = await repository
            .GetAll()
            .SelectMany(issuer =>
                issuer.Securities.SelectMany(security =>
                    security
                        .Listings.Where(listing =>
                            listing.Active
                            && listing.MarketCountryCode != "US"
                            && listing.IdentityState == EquityIdentityState.Verified
                            && !EquityMarketCatalog.CodesAwaitingPrices.Contains(
                                listing.MarketIdentifierCode
                            )
                            && listing.TickerAliases.Any(alias =>
                                alias.Ticker == typedSpelling || alias.Ticker == listedSpelling
                            )
                        )
                        .Select(listing => new
                        {
                            Listing = listing,
                            IssuerName = issuer.Name,
                            Main = issuer.Presentation.EquityListingId == listing.Id,
                        })
                )
            )
            .OrderByDescending(candidate => candidate.Main)
            .ThenBy(candidate => candidate.Listing.MarketIdentifierCode)
            .Take(MaxVenueCandidates)
            .ToListAsync();
        var candidates = byTicker
            .Where(candidate =>
                spellingSet.Contains(candidate.Listing.Ticker)
                || paddedKeySet.Contains(
                    $"{candidate.Listing.MarketIdentifierCode}:{candidate.Listing.Ticker}"
                )
            )
            .Concat(byAlias)
            .OrderByDescending(candidate => candidate.Main)
            .ThenBy(candidate => candidate.Listing.MarketIdentifierCode)
            .ToList();

        // An after-hours line repeats its share's ticker, and a spelling whose own read lands elsewhere would miss. The
        // reader's filter runs before the cap, so a served listing past unserved ones is still named.
        var venues = new List<BareTickerVenue>();
        var seen = new HashSet<Guid>();
        var more = false;
        foreach (
            var candidate in candidates.Where(candidate =>
                EquityMarketCatalog
                    .ByMarketIdentifierCode(candidate.Listing.MarketIdentifierCode)
                    ?.IsExtendedSession(candidate.Listing.MarketIdentifierCode) != true
            )
        )
        {
            if (seen.Contains(candidate.Listing.Id))
                continue;
            var served = covers == null || await covers(candidate.Listing);
            if (!served)
                continue;
            if (venues.Count == MaxNamedVenueSpellings)
            {
                more = true;
                break;
            }
            var spelling = EquityListingSymbol.Display(candidate.Listing);
            var (_, venue, _) = await repository.ResolveListing(
                spelling,
                crossExchangeHint: false,
                includeRetired: false
            );
            if (venue?.Id == candidate.Listing.Id && seen.Add(candidate.Listing.Id))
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
            : $"{reply} A bare ticker reads US listings; {(venues.All(TradesOverTheCounterInUs) ? "over the counter in the US" : "outside the US")} '{symbol.Trim()}' is listed as "
                + string.Join(", ", venues.Select(venue => $"{venue.Symbol} ({venue.IssuerName})"))
                + (more ? ", among others" : "")
                + ". Pass the MIC:TICKER spelling of the one you mean.";

    private static bool TradesOverTheCounterInUs(BareTickerVenue venue) =>
        EquityMarketCatalog.BareTickerCodes.Contains(venue.Listing.MarketIdentifierCode);

    // A MIC:TICKER nobody holds on that exchange often names a listing on another one (XMIL:SAP for Xetra's SAP)
    // or a US share; the reply keeps its "not found" opening and adds where the bare ticker is listed.
    private static async Task<string> NameOtherExchanges(
        this EquityIssuerRepository repository,
        string symbol,
        string ticker,
        string reply
    )
    {
        var (us, _) = await repository.ResolveByTicker(ticker);
        var (venues, more) = await repository.FindVenuesForBareTicker(ticker);
        if (us == null && venues.Count == 0)
            return reply;

        var listed = new List<string>();
        if (us != null)
            listed.Add($"in the US as {ticker.Trim().ToUpperInvariant()} ({us.Name})");
        if (venues.Count > 0)
            listed.Add(
                (us != null ? "outside the US as " : "as ")
                    + string.Join(
                        ", ",
                        venues.Select(venue => $"{venue.Symbol} ({venue.IssuerName})")
                    )
                    + (more ? ", among others" : "")
            );
        return $"{VenueNotFoundOpening(symbol)} '{ticker.Trim()}' is listed {string.Join(", and ", listed)}. Pass that spelling to read it.";
    }

    /// <summary>
    /// <see cref="CommonStockRepositoryExtensions.ResolveCompanyHistoryIncludingDelisted"/> that also accepts
    /// a venue symbol, for readers keyed by the issuer alone (financial statements and facts).
    /// </summary>
    public static async Task<(EquityIssuer Stock, string Error)> ResolveIssuerIncludingDelisted(
        this EquityIssuerRepository repository,
        string symbol
    )
    {
        if (TryParseCallerVenue(symbol, out _, out _))
        {
            var (venueStock, _, venueError) = await repository.ResolveListing(symbol);
            return (venueStock, venueError);
        }

        var (stock, error) = await repository.ResolveCompanyHistoryIncludingDelisted(symbol);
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
            .Where(listing =>
                listing.Active
                && codes.Contains(listing.MarketIdentifierCode)
                && !EquityMarketCatalog.CodesAwaitingPrices.Contains(listing.MarketIdentifierCode)
            )
            .Include(listing => listing.Security)
                .ThenInclude(security => security.Issuer);

        static bool IsReadable(EquityListing claim) =>
            claim.IdentityState == EquityIdentityState.Verified && claim.MarketCountryCode != "US";

        // One claim more than an ambiguity reply names, so the reply can say that others exist.
        static Task<List<EquityListing>> FirstClaims(IQueryable<EquityListing> claims) =>
            claims
                .OrderBy(listing => listing.MarketIdentifierCode)
                .ThenBy(listing => listing.Ticker)
                .ThenBy(listing => listing.Id)
                .Take(CommonStockRepositoryExtensions.MaxNamedCandidates + 1)
                .ToListAsync();

        foreach (var spelling in VenueSpellings(codes, ticker))
        {
            var claims = await FirstClaims(listings.Where(listing => listing.Ticker == spelling));
            // A current claim shadows an alias even when conflicting claims make it ambiguous.
            if (claims.Count == 0)
                claims = await FirstClaims(
                    listings.Where(listing =>
                        listing.IdentityState == EquityIdentityState.Verified
                        && listing.TickerAliases.Any(alias => alias.Ticker == spelling)
                    )
                );
            if (claims.Count > 1)
                return (
                    null,
                    null,
                    CommonStockRepositoryExtensions.NameCandidates(
                        $"Listing '{symbol}' is ambiguous.",
                        "Pass the MIC:TICKER spelling of the one you mean",
                        // Only a line its own spelling answers is offered.
                        [
                            .. claims
                                .Where(IsReadable)
                                .Select(claim =>
                                    $"{claim.MarketIdentifierCode}:{claim.Ticker} ({claim.Security.Issuer.Name})"
                                ),
                        ]
                    ),
                    true
                );
            if (claims.Count == 1)
                return IsReadable(claims[0])
                    ? (claims[0].Security.Issuer, claims[0], null, true)
                    : (null, null, VenueNotFound(symbol), true);
        }
        return (null, null, VenueNotFound(symbol), false);
    }

    /// <summary>
    /// The line that trades on for a <c>MIC:TICKER</c> or suffixed symbol whose own line its exchange replaced with a new
    /// ISIN (<see cref="EquityListingSuccession"/>); null for a bare ticker, for a symbol anything else has or had, and
    /// once the line is no longer the one the evidence proved. No resolver falls back to it: a caller that reads the other
    /// line has to say so (<see cref="ReplacedListing"/>) and keep earlier periods out of it
    /// (<see cref="ReplacedListingPeriod"/>).
    /// </summary>
    public static async Task<ReplacedListing> FindReplacedListing(
        this EquityIssuerRepository repository,
        string symbol,
        CancellationToken cancellationToken = default
    )
    {
        string[] codes;
        var qualified = TryParseCallerVenue(symbol, out var code, out var ticker);
        if (qualified)
        {
            var market = EquityMarketCatalog.ByCallerVenueCode(code);
            codes =
                market == null || market.IsExtendedSession(code)
                    ? [code]
                    : [code, .. market.RegularLineCodes.Where(other => other != code)];
        }
        else if (!TrySplitSuffix(symbol, out codes, out ticker))
            return null;

        // One indexed read answers almost every call, since few symbols were ever replaced.
        var spellings = VenueSpellings(codes, ticker).ToArray();
        var claims = await repository
            .GetListingSuccessions()
            .Include(claim => claim.Listing)
                .ThenInclude(listing => listing.Security)
            .Where(claim =>
                spellings.Contains(claim.Ticker) && codes.Contains(claim.MarketIdentifierCode)
            )
            .OrderBy(claim => claim.ReplacedIsin)
            .Take(2)
            .ToListAsync(cancellationToken);
        if (
            claims is not [{ Listing: var successor } claimed]
            || !successor.Active
            || successor.IsSecondLine
            || successor.IdentityState != EquityIdentityState.Verified
            || EquityMarketCatalog.CodesAwaitingPrices.Contains(successor.MarketIdentifierCode)
            || successor.Security.Isin != claimed.SuccessorIsin
            || successor.Security.EquityIssuerId != claimed.EquityIssuerId
        )
            return null;

        // A provider suffix can be a US ticker's own dot, so anything but a plain US miss keeps the US meaning.
        if (!qualified)
        {
            var (stock, error) = await repository.ResolveByTickerIncludingDelisted(symbol);
            if (stock != null || error != CommonStockRepositoryExtensions.NotFound(symbol))
                return null;
        }
        if ((await repository.FindVenueListing(symbol, codes, ticker)).Claimed)
            return null;
        // Another company's line had the symbol there too, so which of the two the caller remembers is not known.
        var another = await repository
            .GetListings()
            .AnyAsync(
                listing =>
                    spellings.Contains(listing.Ticker)
                    && codes.Contains(listing.MarketIdentifierCode)
                    && listing.Security.EquityIssuerId != claimed.EquityIssuerId,
                cancellationToken
            );
        return another
            ? null
            : new ReplacedListing(
                symbol.Trim().ToUpperInvariant(),
                EquityListingSymbol.Display(successor),
                claimed.EffectiveOn
            );
    }

    // The one readable withdrawn line these codes hold under the first caller spelling that names any; two such
    // lines (one per code) name neither.
    private static async Task<EquityListing> FindReadableRetiredListing(
        this EquityIssuerRepository repository,
        string[] codes,
        string ticker
    )
    {
        var readable = repository
            .GetReadableRetiredVenueListings()
            .Include(listing => listing.Security)
                .ThenInclude(security => security.Issuer)
                    .ThenInclude(issuer => issuer.Presentation)
            .Where(listing => codes.Contains(listing.MarketIdentifierCode));
        foreach (var spelling in VenueSpellings(codes, ticker))
        {
            var lines = await readable
                .Where(listing => listing.Ticker == spelling)
                .Take(2)
                .ToListAsync();
            if (lines.Count > 0)
                return lines.Count == 1 ? lines[0] : null;
        }
        return null;
    }

    // The spellings a venue stores for what a caller typed: the directory writes a class separator as a
    // hyphen and drops London's trailing dot, a numeric market pads its codes to a fixed width, and a
    // caller who repeats the market's own suffix after MIC: (XTSE:TOU.TO) names the unsuffixed listing.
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
        var suffix = codes
            .Select(code => EquityMarketCatalog.ByMarketIdentifierCode(code)?.SymbolSuffix)
            .FirstOrDefault(candidate =>
                !string.IsNullOrEmpty(candidate)
                && ticker.Length > candidate.Length
                && ticker.EndsWith(candidate, StringComparison.OrdinalIgnoreCase)
            );
        var unsuffixed =
            suffix == null ? null : TickerNormalizer.NormalizeListed(ticker[..^suffix.Length]);
        var unsuffixedDirectory =
            unsuffixed == null
                ? null
                : TickerNormalizer.NormalizeListed(
                    string.Join(
                        '-',
                        unsuffixed
                            .TrimEnd('.')
                            .Split([' ', '.', '-'], StringSplitOptions.RemoveEmptyEntries)
                    )
                );

        return new[] { ticker, directory, padded, unsuffixed, unsuffixedDirectory }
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
                string.Equals(market.SymbolSuffix, suffix, StringComparison.OrdinalIgnoreCase)
            )
            .SelectMany(market => market.MarketIdentifierCodes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        ticker = TickerNormalizer.NormalizeListed(trimmed[..dot]);
        return codes.Length > 0 && ticker != null;
    }

    private static string VenueNotFound(string symbol) =>
        $"{VenueNotFoundOpening(symbol)} Use a bare ticker for a US listing, or MIC:TICKER "
        + "(for example XPAR:AIR or XLON:BP) for a listing on another exchange.";

    private static string VenueNotFoundOpening(string symbol) => $"Listing '{symbol}' not found.";
}
