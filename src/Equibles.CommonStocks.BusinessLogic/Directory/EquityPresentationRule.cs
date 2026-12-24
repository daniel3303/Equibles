using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

/// <summary>
/// Which listing presents a company. The first directory row seen sets it, and it moves off a line that cannot present
/// the company: a withdrawn or unverified non-US line of a company with no CIK (the SEC sync owns the presentation of a
/// company with one), an extended-session line, which gives way to a regular line of its own share, or a line quoted
/// outside its market's currency (Eiffage's dollar line in Paris, Konami's yen line in London), which gives way to a
/// line of its share quoted in its own market's currency, in the same country or the share's ISIN country. A healthy
/// line of a company with no CIK also gives way to a far busier line of its own market (<see cref="Busier"/>), and a
/// preferred share's line gives way to the company's ordinary share on the markets that the ordinary share presents.
/// </summary>
public static class EquityPresentationRule
{
    private static readonly IReadOnlyDictionary<string, string> EmptyCurrencies = new Dictionary<
        string,
        string
    >(StringComparer.Ordinal);

    /// <summary>Only a line with a session with volume in this many days takes a company's presentation.</summary>
    public const int QuietDays = 14;

    /// <summary>The days over which two lines' volumes are compared.</summary>
    public const int VolumeDays = 30;

    // Every move needs the other line ten times busier, so a move back needs a hundredfold swing and two thin lines that
    // each trade within the window never swap the company's page; a line with no volume in it gives way to any traded line.
    public const int BusierMargin = 10;

    /// <summary>
    /// A line that can present a company: active, still in its directory, verified, a company share rather than an
    /// exchange-traded product, on a regular session and on a market whose lines may present one. A second line
    /// (<see cref="EquityListing.IsSecondLine"/>) never can, even when no other line of the company is left.
    /// </summary>
    public static bool IsEligible(
        EquitySecurity security,
        EquityListing listing,
        IReadOnlyCollection<string> extendedSessionCodes
    ) =>
        IsHealthy(listing)
        && !listing.IsSecondLine
        && security.SecurityType
            is not (EquitySecurityKind.ExchangeTradedFund or EquitySecurityKind.ExchangeTradedNote)
        && !extendedSessionCodes.Contains(listing.MarketIdentifierCode, StringComparer.Ordinal)
        && !EquityMarketCatalog.NeverPresentingCodes.Contains(
            listing.MarketIdentifierCode,
            StringComparer.Ordinal
        );

    /// <summary>Active, directory-listed and verified: the live directory shows a company presented by it.</summary>
    public static bool IsHealthy(EquityListing listing) =>
        listing
            is {
                Active: true,
                IsDirectoryListed: true,
                IdentityState: EquityIdentityState.Verified
            };

    /// <summary>
    /// Moves each company the rule gives a replacement line, keeping any healthy replaced line as the previous
    /// presentation, and returns how many moved.
    /// </summary>
    public static int Apply(
        IEnumerable<EquityIssuer> issuers,
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies = null,
        IReadOnlyCollection<string> ordinaryPresentedCodes = null
    )
    {
        var moves = issuers
            .Select(issuer =>
                (
                    Issuer: issuer,
                    Line: Replacement(
                        issuer,
                        extendedSessionCodes,
                        marketCurrencies,
                        ordinaryPresentedCodes
                    )
                )
            )
            .Where(move => move.Line != null)
            .ToList();
        foreach (var (issuer, line) in moves)
        {
            var previous = Presented(issuer);
            if (previous != null && IsHealthy(previous))
            {
                issuer.Presentation.PreviousListing = previous;
                ClearPairsBetweenClasses(issuer, previous, line);
            }
            else if (
                ReferenceEquals(issuer.Presentation.PreviousListing, line)
                || (line.Id != Guid.Empty && issuer.Presentation.PreviousEquityListingId == line.Id)
            )
            {
                issuer.Presentation.PreviousListing = null;
                issuer.Presentation.PreviousEquityListingId = null;
            }
            issuer.Presentation.Listing = line;
        }
        return moves.Count;
    }

    // A source may state the whole company's share count on each of its share classes, so when the presentation passes from
    // one class to another neither stored pair can be read as the company's: both are dropped with the move, and whoever
    // owns the presented line's figures states them again.
    private static void ClearPairsBetweenClasses(
        EquityIssuer issuer,
        EquityListing previous,
        EquityListing line
    )
    {
        var left = SecurityOf(issuer, previous);
        var taken = SecurityOf(issuer, line);
        if (left == null || ReferenceEquals(left, taken))
            return;
        foreach (var security in new[] { left, taken })
        {
            security.SharesOutstanding = 0;
            security.MarketCapitalization = 0;
        }
    }

    /// <summary>
    /// Gives a company with no CIK the presentation of its share's home line, a line a directory admitted as the share's
    /// home on a market of the share's issuing country (its ISIN's), when it is presented on another country's line of
    /// the same share (one admitted before the home market was read), keeping a healthy replaced line as the previous
    /// presentation. Returns whether it moved. A US presentation, another share's line and a line that cannot present
    /// are never moved or taken, and neither is a line outside the issuing country, so two home lines of one share in
    /// two countries never take the company from each other. The caller offers a line only in the pass that makes it
    /// presentable, so a company already presented beside its home line stays where it is. A register home line
    /// can also take over from a foreign line whose share's previous home line ended on this market.
    /// </summary>
    public static bool PresentHomeLine(
        EquityIssuer issuer,
        EquityListing home,
        IReadOnlyCollection<string> extendedSessionCodes,
        bool registerLed = false
    )
    {
        var presented = Presented(issuer);
        if (
            issuer.Cik != null
            || home?.Security?.Isin is not { Length: >= 2 } isin
            || home.MarketCountryCode == null
            || !isin.StartsWith(home.MarketCountryCode, StringComparison.Ordinal)
            || presented?.MarketCountryCode is null or "US"
            || ReferenceEquals(presented, home)
            || presented.MarketCountryCode == home.MarketCountryCode
            || !IsEligible(home.Security, home, extendedSessionCodes)
            || !Lines(issuer)
                .Any(line =>
                    ReferenceEquals(line.Listing, presented)
                    && (
                        ReferenceEquals(line.Security, home.Security)
                        || registerLed
                            && line.Security.Listings.Any(old =>
                                old.DelistedOn != null
                                && !old.IsSecondLine
                                && old.MarketCountryCode == home.MarketCountryCode
                                && old.SourceIdentifiers.Any(claim =>
                                    claim.Source == EquityMarketCatalog.RegisterDirectorySource
                                )
                            )
                    )
                )
        )
            return false;
        if (IsHealthy(presented))
            issuer.Presentation.PreviousListing = presented;
        issuer.Presentation.Listing = home;
        return true;
    }

    /// <summary>
    /// Moves each company to the busier line <see cref="Busier"/> gives it, keeping the line it left as the previous
    /// presentation, and returns how many moved.
    /// </summary>
    public static int ApplyBusier(
        IEnumerable<EquityIssuer> issuers,
        IReadOnlyDictionary<Guid, EquityLineActivity> activity,
        IReadOnlyCollection<string> extendedSessionCodes,
        DateOnly today,
        IReadOnlyDictionary<string, string> marketCurrencies = null,
        IReadOnlyCollection<string> ordinaryPresentedCodes = null
    )
    {
        var moves = issuers
            .Select(issuer =>
                (
                    Issuer: issuer,
                    Line: Busier(
                        issuer,
                        activity,
                        extendedSessionCodes,
                        today,
                        marketCurrencies,
                        ordinaryPresentedCodes
                    )
                )
            )
            .Where(move => move.Line != null)
            .ToList();
        foreach (var (issuer, line) in moves)
        {
            issuer.Presentation.PreviousListing = Presented(issuer);
            issuer.Presentation.Listing = line;
        }
        return moves.Count;
    }

    /// <summary>
    /// The line of the presented line's own market that takes a company with no CIK from its healthy, regular-session
    /// presented line, or null to keep it: when the presented line traded under a tenth of the other line's volume over
    /// <see cref="VolumeDays"/> days, so a line with no volume in that window gives way to any traded line. Only a line
    /// that itself traded within <see cref="QuietDays"/> days takes over, and the busiest wins. A line quoted in its
    /// market's currency moves only onto another line quoted in its market's currency, and an ordinary share on a venue of
    /// <paramref name="ordinaryPresentedCodes"/> never gives way to a preferred one, however busy.
    /// </summary>
    public static EquityListing Busier(
        EquityIssuer issuer,
        IReadOnlyDictionary<Guid, EquityLineActivity> activity,
        IReadOnlyCollection<string> extendedSessionCodes,
        DateOnly today,
        IReadOnlyDictionary<string, string> marketCurrencies = null,
        IReadOnlyCollection<string> ordinaryPresentedCodes = null
    )
    {
        marketCurrencies ??= EmptyCurrencies;
        var presented = Presented(issuer);
        if (
            issuer.Cik != null
            || presented?.MarketCountryCode is null or "US"
            || !IsHealthy(presented)
            || extendedSessionCodes.Contains(presented.MarketIdentifierCode, StringComparer.Ordinal)
        )
            return null;
        var since = today.AddDays(-QuietDays);
        var own = activity.GetValueOrDefault(presented.Id);
        var presentedInMarketCurrency =
            IsQuotedInMarketCurrency(presented, marketCurrencies) == true;
        var keepsOrdinary =
            IsOn(presented, ordinaryPresentedCodes)
            && SecurityOf(issuer, presented)?.SecurityType == EquitySecurityKind.OrdinaryShare;
        return Lines(issuer)
            .Where(line =>
                line.Listing.Id != presented.Id
                && line.Listing.MarketCountryCode == presented.MarketCountryCode
                && IsEligible(line.Security, line.Listing, extendedSessionCodes)
                && !(
                    keepsOrdinary && line.Security.SecurityType == EquitySecurityKind.PreferredShare
                )
                && (
                    !presentedInMarketCurrency
                    || IsQuotedInMarketCurrency(line.Listing, marketCurrencies) == true
                )
                && activity.TryGetValue(line.Listing.Id, out var other)
                && other.LastTradedOn >= since
                && own.Volume * BusierMargin < other.Volume
            )
            .OrderByDescending(line => activity[line.Listing.Id].Volume)
            .ThenBy(line => line.Listing.ListedOn ?? DateOnly.MaxValue)
            .ThenBy(line => line.Listing.MarketIdentifierCode, StringComparer.Ordinal)
            .ThenBy(line => line.Listing.Ticker, StringComparer.Ordinal)
            .Select(line => line.Listing)
            .FirstOrDefault();
    }

    /// <summary>
    /// The listing that replaces the issuer's presented one, or null to keep it. Among several, the presented line's
    /// own share wins, then a line on its ISIN's own country's market, then one on another market that is home to the share
    /// (<see cref="EquityHomeMarket"/>), then one quoted in its market's currency, then the earliest admitted, then MIC
    /// and ticker: the answer never moves with a day's trading. <paramref name="marketCurrencies"/> maps each catalog
    /// venue code to its market's currency. <paramref name="ordinaryPresentedCodes"/> are the venue codes of the markets
    /// where the ordinary share presents a company: there a preferred share's line gives way to the only ordinary line,
    /// and to none when several could take it. Elsewhere a preferred share can be the main line, so it stays.
    /// </summary>
    public static EquityListing Replacement(
        EquityIssuer issuer,
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies = null,
        IReadOnlyCollection<string> ordinaryPresentedCodes = null
    )
    {
        marketCurrencies ??= EmptyCurrencies;
        var lines = Lines(issuer);
        var presented = Presented(issuer);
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
        else if (
            OrdinaryLine(
                issuer,
                lines,
                presented,
                presentedSecurity,
                extendedSessionCodes,
                ordinaryPresentedCodes
            ) is
            { } ordinary
        )
            return ordinary;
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
                EquityHomeMarket.IsHome(line.Security.Isin, line.Listing.MarketCountryCode)
            )
            .ThenByDescending(line =>
                IsQuotedInMarketCurrency(line.Listing, marketCurrencies) == true
            )
            .ThenBy(line => line.Listing.ListedOn ?? DateOnly.MaxValue)
            .ThenBy(line => line.Listing.MarketIdentifierCode, StringComparer.Ordinal)
            .ThenBy(line => line.Listing.Ticker, StringComparer.Ordinal)
            .Select(line => line.Listing)
            .FirstOrDefault();
    }

    // The only ordinary line of the presented preferred share's country on a market that the ordinary share presents.
    private static EquityListing OrdinaryLine(
        EquityIssuer issuer,
        IEnumerable<(EquitySecurity Security, EquityListing Listing)> lines,
        EquityListing presented,
        EquitySecurity presentedSecurity,
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyCollection<string> ordinaryPresentedCodes
    )
    {
        if (
            issuer.Cik != null
            || presentedSecurity?.SecurityType != EquitySecurityKind.PreferredShare
            || !IsOn(presented, ordinaryPresentedCodes)
        )
            return null;
        var ordinary = lines
            .Where(line =>
                line.Security.SecurityType == EquitySecurityKind.OrdinaryShare
                && line.Listing.MarketCountryCode == presented.MarketCountryCode
                && IsOn(line.Listing, ordinaryPresentedCodes)
                && IsEligible(line.Security, line.Listing, extendedSessionCodes)
            )
            .Select(line => line.Listing)
            .Take(2)
            .ToList();
        return ordinary.Count == 1 ? ordinary[0] : null;
    }

    private static bool IsOn(EquityListing listing, IReadOnlyCollection<string> codes) =>
        listing.MarketIdentifierCode != null
        && codes != null
        && codes.Contains(listing.MarketIdentifierCode, StringComparer.Ordinal);

    private static EquitySecurity SecurityOf(EquityIssuer issuer, EquityListing listing) =>
        Lines(issuer)
            .Where(line => ReferenceEquals(line.Listing, listing))
            .Select(line => line.Security)
            .FirstOrDefault();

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

    private static List<(EquitySecurity Security, EquityListing Listing)> Lines(
        EquityIssuer issuer
    ) =>
        issuer
            .Securities.SelectMany(security =>
                security.Listings.Select(listing => (Security: security, Listing: listing))
            )
            .ToList();

    // The presented listing, found among the issuer's own lines when the navigation is not loaded.
    private static EquityListing Presented(EquityIssuer issuer) =>
        issuer.Presentation?.Listing
        ?? (
            issuer.Presentation == null
                ? null
                : Lines(issuer)
                    .Select(line => line.Listing)
                    .FirstOrDefault(listing => listing.Id == issuer.Presentation.EquityListingId)
        );
}

/// <summary>How a line traded lately: its newest session with volume and its volume over the comparison window.</summary>
public readonly record struct EquityLineActivity(DateOnly? LastTradedOn, long Volume);
