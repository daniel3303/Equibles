using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories.Extensions;

public static class CommonStockRepositoryExtensions
{
    /// <summary>
    /// The most candidates an ambiguity reply names. A reader asks for one more, so <see cref="NameCandidates"/> can say that
    /// others exist.
    /// </summary>
    public const int MaxNamedCandidates = 5;

    /// <summary>
    /// The current exact listing identities whose authoritative ticker claim resolves to one
    /// active filer. Market-wide readers use this after materializing source rows so a stale row
    /// cannot publish a ticker that became delisted or ambiguously claimed after ingestion.
    /// </summary>
    public static async Task<HashSet<ListedSecurityKey>> GetUniqueActiveListingKeys(
        this EquityIssuerRepository repository,
        CancellationToken cancellationToken = default
    )
    {
        var stocks = await repository
            .GetCurrentUsListedCompanies()
            .Select(stock => new
            {
                stock.Id,
                Ticker = UsEquityDirectory.MainLine(stock).Ticker,
                ReferenceTickers = stock
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US" && (nativeListing.IsReferenceListed)
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList(),
            })
            .ToListAsync(cancellationToken);
        var stockIds = stocks.Select(stock => stock.Id).ToList();
        var delistedRows = await repository
            .GetDelistedListings()
            .Where(listing => stockIds.Contains(listing.EquityIssuerId))
            .Select(listing => new ListedSecurityKey(listing.EquityIssuerId, listing.ListedTicker))
            .ToListAsync(cancellationToken);
        var primaryByStock = stocks.ToDictionary(stock => stock.Id, stock => stock.Ticker);
        var delisted = delistedRows
            .Select(listing =>
            {
                var primary = primaryByStock.GetValueOrDefault(listing.CommonStockId);
                var listedTicker =
                    primary != null
                    && string.Equals(
                        TickerNormalizer.NormalizeDashListed(listing.ListedTicker),
                        TickerNormalizer.NormalizeDashListed(primary),
                        StringComparison.OrdinalIgnoreCase
                    )
                        ? primary
                        : listing.ListedTicker;
                return new ListedSecurityKey(listing.CommonStockId, listedTicker);
            })
            .ToHashSet();

        return stocks
            .SelectMany(stock =>
                new[] { stock.Ticker }
                    .Concat(stock.ReferenceTickers ?? [])
                    .Where(ticker => !string.IsNullOrWhiteSpace(ticker))
                    .Distinct(StringComparer.Ordinal)
                    .Select(ticker => new KeyValuePair<string, ListedSecurityKey>(
                        ticker,
                        new ListedSecurityKey(
                            stock.Id,
                            string.Equals(
                                TickerNormalizer.NormalizeDashListed(ticker),
                                TickerNormalizer.NormalizeDashListed(stock.Ticker),
                                StringComparison.OrdinalIgnoreCase
                            )
                                ? stock.Ticker
                                : ticker
                        )
                    ))
            )
            .Where(claim => !delisted.Contains(claim.Value))
            .GroupBy(claim => claim.Key, StringComparer.Ordinal)
            .Where(group =>
                group.Select(claim => claim.Value.CommonStockId).Distinct().Count() == 1
            )
            .SelectMany(group => group.Select(claim => claim.Value))
            .ToHashSet();
    }

    /// <summary>
    /// Current US-listed issuers whose main US line or a US reference listing carries
    /// exactly this ticker. Each branch filters one listing's ticker so PostgreSQL starts from
    /// the ticker index; an OR across both listings walked every directory issuer.
    /// </summary>
    public static IQueryable<Guid> GetUsTickerOwnerIds(
        this EquityIssuerRepository repository,
        string listedTicker
    )
    {
        return repository
            .GetCurrentUsDirectory()
            .Where(candidate => candidate.Presentation.Listing.Ticker == listedTicker)
            .Select(candidate => candidate.Id)
            .Union(repository.GetStoodInForUsTickerOwnerIds(listedTicker))
            .Union(repository.GetUsReferenceTickerOwnerIds(listedTicker));
    }

    private static IQueryable<Guid> GetStoodInForUsTickerOwnerIds(
        this EquityIssuerRepository repository,
        string listedTicker
    )
    {
        return repository
            .GetHomePresentedUsCompanies()
            .Where(candidate => candidate.Presentation.PreviousListing.Ticker == listedTicker)
            .Select(candidate => candidate.Id);
    }

    /// <summary>
    /// Current US-listed issuers holding a US reference listing with exactly this ticker, one id per issuer. Each branch
    /// is a flat join from the ticker index, which keeps the lookup off the whole directory.
    /// </summary>
    public static IQueryable<Guid> GetUsReferenceTickerOwnerIds(
        this EquityIssuerRepository repository,
        string listedTicker
    )
    {
        return HoldersOfUsReferenceTicker(repository.GetCurrentUsDirectory(), listedTicker)
            .Union(
                HoldersOfUsReferenceTicker(repository.GetHomePresentedUsCompanies(), listedTicker)
            );
    }

    private static IQueryable<Guid> HoldersOfUsReferenceTicker(
        IQueryable<EquityIssuer> issuers,
        string listedTicker
    )
    {
        return issuers
            .SelectMany(
                candidate => candidate.Securities.SelectMany(security => security.Listings),
                (candidate, listing) => new { candidate.Id, Listing = listing }
            )
            .Where(claim =>
                claim.Listing.MarketCountryCode == "US"
                && claim.Listing.IsReferenceListed
                && claim.Listing.Ticker == listedTicker
            )
            .Select(claim => claim.Id);
    }

    /// <summary>
    /// Issuers whose US listing carried exactly this ticker and no longer trades under it: the
    /// listing is retired, or its issuer left the current US directory. One id per issuer.
    /// </summary>
    public static IQueryable<Guid> GetRetiredUsTickerOwnerIds(
        this EquityIssuerRepository repository,
        string listedTicker
    )
    {
        return repository
            .GetAll()
            .Where(candidate => candidate.Presentation != null)
            .SelectMany(
                candidate => candidate.Securities.SelectMany(security => security.Listings),
                (candidate, listing) =>
                    new
                    {
                        candidate.Id,
                        Presentation = candidate.Presentation.Listing,
                        StoodInFor = candidate.Presentation.PreviousListing,
                        Listing = listing,
                    }
            )
            .Where(claim =>
                claim.Listing.MarketCountryCode == "US"
                && claim.Listing.Ticker == listedTicker
                && (
                    !claim.Listing.Active
                    || !(
                        claim.Presentation.MarketCountryCode == "US" && claim.Presentation.Active
                        || claim.Presentation.MarketCountryCode != null
                            && claim.Presentation.MarketCountryCode != "US"
                            && claim.StoodInFor.MarketCountryCode == "US"
                            && claim.StoodInFor.Active
                    )
                )
            )
            .Select(claim => claim.Id)
            .Distinct();
    }

    public static async Task<(EquityIssuer Stock, string Error)> ResolveByTicker(
        this EquityIssuerRepository repository,
        string ticker
    )
    {
        if (EquityListingSymbol.TryParse(ticker, out _, out _))
            return (null, EquityListingSymbol.UsOnlyNotice(ticker));
        var (stock, ambiguity) = await repository.ResolveCurrentByTicker(ticker);
        return stock != null ? (stock, null) : (null, ambiguity ?? NotFound(ticker));
    }

    /// <summary>
    /// <see cref="ResolveByTicker"/> and <see cref="SecondaryTickerPolicy.ResolveListedTicker"/> for a list, in two reads:
    /// the exact US line of each ticker that one company alone claims and that names one active line of it. A ticker
    /// left out is not unknown, only not settled here (two claimants, a retired line, a dotted ticker claimed in both
    /// spellings, a symbol outside the US), so its caller asks ResolveByTicker.
    /// </summary>
    public static async Task<
        IReadOnlyDictionary<string, (EquityIssuer Stock, EquityListing Line)>
    > ResolveByTickers(this EquityIssuerRepository repository, IReadOnlyCollection<string> tickers)
    {
        var resolved = new Dictionary<string, (EquityIssuer Stock, EquityListing Line)>(
            StringComparer.Ordinal
        );
        var asked = tickers
            .Select(ticker =>
                (
                    Ticker: ticker,
                    Typed: TickerNormalizer.Normalize(ticker),
                    Dashed: TickerNormalizer.NormalizeDashListed(ticker)
                )
            )
            .Where(ticker => ticker.Typed != null)
            .ToList();
        if (asked.Count == 0)
            return resolved;

        var spellings = asked
            .SelectMany(ticker => new[] { ticker.Typed, ticker.Dashed })
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // Every holder of a spelling, whatever its line's flags and state: the claims are counted below, because the
        // same conditions in SQL make PostgreSQL read whole tables. So does this read inside the next one: together
        // they join more tables than the planner reorders.
        var holderIds = await repository
            .GetListings()
            .Where(listing =>
                listing.MarketCountryCode == "US" && spellings.Contains(listing.Ticker)
            )
            .Select(listing => listing.Security.EquityIssuerId)
            .Distinct()
            .ToListAsync();
        var holders = await repository
            .GetCurrentUsListedCompanies()
            .Where(issuer => holderIds.Contains(issuer.Id))
            .AsSingleQuery()
            .ToListAsync();
        var claims = holders
            .SelectMany(stock =>
                ClaimedUsTickers(stock).Select(ticker => (Ticker: ticker, Stock: stock))
            )
            .ToLookup(claim => claim.Ticker, claim => claim.Stock, StringComparer.Ordinal);

        foreach (var (ticker, typed, dashed) in asked)
        {
            var claimants = claims[typed].ToList();
            // Which spelling of a dotted ticker wins depends on the kind of each claim, so the claims of both count.
            if (dashed != typed)
                claimants.AddRange(claims[dashed]);
            if (claimants.Count != 1)
                continue;

            var stock = claimants[0];
            var listedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, ticker);
            var lines = UsLines(stock).Where(line => line.Ticker == listedTicker).Take(2).ToList();
            if (lines is [{ Active: true } line])
                resolved[ticker] = (stock, line);
        }
        return resolved;
    }

    // The tickers ResolveByTicker finds a company under: its main US line, its US reference lines in any state and its
    // active US directory lines.
    private static IEnumerable<string> ClaimedUsTickers(EquityIssuer stock) =>
        UsLines(stock)
            .Where(line => line.IsReferenceListed || line.Active && line.IsDirectoryListed)
            .Append(UsEquityDirectory.MainLine(stock))
            .Select(line => line.Ticker)
            .Distinct(StringComparer.Ordinal);

    private static IEnumerable<EquityListing> UsLines(EquityIssuer stock) =>
        stock
            .Securities.SelectMany(security => security.Listings)
            .Where(listing => listing.MarketCountryCode == "US");

    /// <summary>
    /// ResolveByTicker for historical reads: when no current issuer trades the ticker, the one
    /// issuer whose retired US listing carried it answers (a delisted company, or a listed one
    /// that changed ticker). Two former claimants fail closed, naming each one's listing, and a current owner always
    /// wins. A <see cref="UsListingId"/> names the company of that listing, whoever has its ticker now.
    /// </summary>
    public static async Task<(EquityIssuer Stock, string Error)> ResolveByTickerIncludingDelisted(
        this EquityIssuerRepository repository,
        string ticker
    )
    {
        if (EquityListingSymbol.TryParse(ticker, out _, out _))
            return (null, EquityListingSymbol.UsOnlyNotice(ticker));
        if (UsListingId.TryParse(ticker, out var listingId))
        {
            var (company, _) = await repository.ResolveUsListingById(listingId);
            return (company, company == null ? UsListingId.NotFound(listingId) : null);
        }
        var (stock, ambiguity) = await repository.ResolveCurrentByTicker(ticker);
        if (stock != null)
            return (stock, null);
        var normalized = TickerNormalizer.Normalize(ticker);
        if (ambiguity != null || normalized == null)
            return (null, ambiguity ?? NotFound(ticker));

        string[] spellings = [normalized, normalized.Replace('.', '-')];
        foreach (var spelling in spellings.Distinct(StringComparer.Ordinal))
        {
            // A ticker a listed company still trades, even off the directory, is never handed back.
            var stillTraded = await repository
                .GetCurrentUsListedCompanies()
                .AnyAsync(candidate =>
                    candidate.Securities.Any(security =>
                        security.Listings.Any(listing =>
                            listing.MarketCountryCode == "US"
                            && listing.Active
                            && listing.Ticker == spelling
                        )
                    )
                );
            if (stillTraded)
                return (null, NotFound(ticker));
            var ownerIds = await repository
                .GetRetiredUsTickerOwnerIds(spelling)
                .OrderBy(id => id)
                .Take(2)
                .ToListAsync();
            if (ownerIds.Count > 1)
                return (null, await repository.NameFormerLines(Ambiguous(ticker), spelling));
            if (ownerIds.Count == 1)
                return (
                    await repository.GetAll().FirstAsync(candidate => candidate.Id == ownerIds[0]),
                    null
                );
        }
        return (null, NotFound(ticker));
    }

    /// <summary>
    /// <see cref="ResolveByTicker"/>, plus a company that left the US market read under its own main
    /// line, with the ticker a listing-scoped read takes. Any other retired ticker stays not found: a
    /// retired sibling (a warrant, a unit, a closed fund series) and a former ticker of a company that
    /// still trades look the same once retired, and a retired fund line no longer keeps its read to
    /// that one series, so either would answer with another security's data. A <see cref="UsListingId"/> says which line
    /// it is: one that trades reads its own scope and any other its company's, except a line of a fund, whose siblings
    /// are other funds.
    /// </summary>
    public static async Task<(
        EquityIssuer Stock,
        string ReadTicker,
        string Error
    )> ResolveByTickerForHistory(this EquityIssuerRepository repository, string ticker)
    {
        if (UsListingId.TryParse(ticker, out var listingId))
            return await repository.ResolveListingForHistory(listingId);
        var (stock, error) = await repository.ResolveByTicker(ticker);
        if (stock != null)
            return (stock, ticker, null);
        var (former, formerError) = await repository.ResolveByTickerIncludingDelisted(ticker);
        if (former == null)
            return (null, null, formerError ?? error);
        var main = UsEquityDirectory.MainLine(former);
        var delistedMainLine =
            main is { MarketCountryCode: "US", Active: false, WasReferenceListed: false }
            && SecondaryTickerPolicy.ResolveListedTicker(former, ticker) == main.Ticker;
        return delistedMainLine ? (former, main.Ticker, null) : (null, null, error);
    }

    /// <summary>
    /// A company-level history read keeps the ordinary ticker lookup and checks whether the company can stand for a
    /// requested US listing ID. Registrant documents can still be found by the unguarded issuer-identity lookup.
    /// </summary>
    public static async Task<(
        EquityIssuer Stock,
        string Error
    )> ResolveCompanyHistoryIncludingDelisted(this EquityIssuerRepository repository, string ticker)
    {
        if (!UsListingId.TryParse(ticker, out var listingId))
            return await repository.ResolveByTickerIncludingDelisted(ticker);

        var (stock, _, error) = await repository.ResolveListingForHistory(listingId);
        return (stock, error);
    }

    private static async Task<(
        EquityIssuer Stock,
        string ReadTicker,
        string Error
    )> ResolveListingForHistory(this EquityIssuerRepository repository, Guid listingId)
    {
        var (stock, line) = await repository.ResolveUsListingById(listingId);
        if (line == null)
            return (null, null, UsListingId.NotFound(listingId));
        if (SecondaryTickerPolicy.ResolveExactUsListing(stock, line.Ticker)?.Id == line.Id)
            return (stock, line.Ticker, null);
        var main = UsEquityDirectory.MainLine(stock);
        return
            main is { MarketCountryCode: "US" }
            && !main.WasReferenceListed
            && !line.WasReferenceListed
            && !UsEquityDirectory.IsFundRegistrant(stock)
            ? (stock, main.Ticker, null)
            : (
                null,
                null,
                $"{UsListingId.Describe(stock.Name, line)}: this data is kept for the company as a whole, so it cannot be read for this one listing."
            );
    }

    /// <summary>
    /// What a bare ticker no current US issuer answers held before, read from retired US listings under the
    /// literal and the dash-folded spelling: the one former issuer's new US ticker or its delisting (always the delisting
    /// for a fund whose issuer's main line is another security, a sibling fund), or a note that
    /// several former issuers held it, naming each one's listing. A <see cref="UsListingId"/> describes that listing. A
    /// venue symbol, a listing that trades, or a ticker nothing retired carried, returns None.
    /// </summary>
    public static async Task<RetiredUsTickerInfo> DescribeRetiredUsTicker(
        this EquityIssuerRepository repository,
        string ticker
    )
    {
        if (EquityListingSymbol.TryParse(ticker, out _, out _))
            return RetiredUsTickerInfo.None;
        if (UsListingId.TryParse(ticker, out var listingId))
        {
            var (company, line) = await repository.ResolveUsListingById(listingId);
            if (line is not { Active: false })
                return RetiredUsTickerInfo.None;
            var main = UsEquityDirectory.MainLine(company);
            return new RetiredUsTickerInfo(
                true,
                WhereItWent(
                    line.Ticker,
                    line.Ticker,
                    company.Name,
                    main,
                    main?.EquitySecurityId == line.EquitySecurityId
                        || !UsEquityDirectory.IsFundRegistrant(company),
                    line.DelistedOn
                )
            );
        }
        var normalized = TickerNormalizer.Normalize(ticker);
        if (normalized == null)
            return RetiredUsTickerInfo.None;

        var shown = ticker.Trim();
        string[] spellings = [normalized, normalized.Replace('.', '-')];
        foreach (var spelling in spellings.Distinct(StringComparer.Ordinal))
        {
            var ownerIds = await repository
                .GetRetiredUsTickerOwnerIds(spelling)
                .Take(2)
                .ToListAsync();
            if (ownerIds.Count > 1)
                return new RetiredUsTickerInfo(
                    true,
                    await repository.NameFormerLines(
                        $"US ticker '{shown}' was held by more than one company that no longer trades under it.",
                        spelling
                    )
                );
            if (ownerIds.Count == 0)
                continue;

            var former = await repository
                .GetAll()
                .Where(candidate => candidate.Id == ownerIds[0])
                .Select(candidate => new
                {
                    candidate.Name,
                    Presentation = UsEquityDirectory.MainLine(candidate),
                    MainLineSucceeds = !UsEquityDirectory.IsFundRegistrant(candidate)
                        || !candidate.Securities.Any(security =>
                            security.Id != UsEquityDirectory.MainLine(candidate).EquitySecurityId
                            && security.Listings.Any(listing =>
                                listing.MarketCountryCode == "US" && listing.Ticker == spelling
                            )
                        ),
                    DelistedOn = candidate
                        .Securities.SelectMany(security => security.Listings)
                        .Where(listing =>
                            listing.MarketCountryCode == "US"
                            && listing.Ticker == spelling
                            && listing.DelistedOn != null
                        )
                        .OrderByDescending(listing => listing.DelistedOn)
                        .Select(listing => listing.DelistedOn)
                        .FirstOrDefault(),
                })
                .FirstAsync();
            return new RetiredUsTickerInfo(
                true,
                WhereItWent(
                    shown,
                    spelling,
                    former.Name,
                    former.Presentation,
                    former.MainLineSucceeds,
                    former.DelistedOn
                )
            );
        }
        return RetiredUsTickerInfo.None;
    }

    public static string NotFound(string ticker) => $"Stock '{ticker}' not found.";

    /// <summary>
    /// The opening of every reply to a US ticker several companies claim; the claimants follow it
    /// (<see cref="UsListingIdResolutionExtensions.NameCurrentLines"/>,
    /// <see cref="UsListingIdResolutionExtensions.NameFormerLines"/>).
    /// </summary>
    public static string Ambiguous(string ticker) => $"Listed security '{ticker}' is ambiguous.";

    /// <summary>
    /// Whether a resolution error says that several listings claim the symbol, in the US or on a venue, with or without the
    /// claimants after it.
    /// </summary>
    public static bool IsAmbiguousError(string error) =>
        !string.IsNullOrEmpty(error) && error.Contains("is ambiguous.", StringComparison.Ordinal);

    /// <summary>
    /// <paramref name="reply"/>, then <paramref name="lead"/> and the first <see cref="MaxNamedCandidates"/> candidates,
    /// saying so when there are more. Without candidates the reply is unchanged.
    /// </summary>
    public static string NameCandidates(
        string reply,
        string lead,
        IReadOnlyCollection<string> candidates
    ) =>
        candidates.Count == 0
            ? reply
            : $"{reply} {lead}: {string.Join("; ", candidates.Take(MaxNamedCandidates))}"
                + (candidates.Count > MaxNamedCandidates ? ", among others." : ".");

    // A company that trades under another US ticker now is named by it, unless that line is a sibling fund's; otherwise
    // the line was delisted.
    private static string WhereItWent(
        string symbol,
        string ticker,
        string companyName,
        EquityListing main,
        bool mainSucceeds,
        DateOnly? delistedOn
    ) =>
        mainSucceeds && main is { MarketCountryCode: "US", Active: true } && main.Ticker != ticker
            ? $"US listing '{symbol}' is now listed as '{main.Ticker}' ({companyName})."
        : delistedOn is { } day
            ? $"US listing '{symbol}' ({companyName}) was delisted on {day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}."
        : $"US listing '{symbol}' ({companyName}) was delisted.";

    // The current US directory owner of a ticker, or the reply naming the claimants when two current issuers claim it.
    private static async Task<(EquityIssuer Stock, string Ambiguity)> ResolveCurrentByTicker(
        this EquityIssuerRepository repository,
        string ticker
    )
    {
        var normalized = TickerNormalizer.Normalize(ticker);
        if (normalized == null)
            return (null, null);

        var literal = normalized;
        var folded = TickerNormalizer.NormalizeDashListed(normalized) ?? literal;

        // Keep the index-led two-owner bound, but load those owners and their listings in the
        // same statement. A second round trip both cost latency and raced a presentation change.
        Task<List<EquityIssuer>> FindOwners(string listedTicker)
        {
            var ownerIds = repository.GetUsTickerOwnerIds(listedTicker).OrderBy(id => id).Take(2);
            return repository
                .GetCurrentUsListedCompanies()
                .Where(candidate => ownerIds.Contains(candidate.Id))
                .AsSingleQuery()
                .ToListAsync();
        }

        var authoritativeOwners = await FindOwners(literal);
        if (authoritativeOwners.Select(candidate => candidate.Id).Distinct().Count() > 1)
            return (null, await repository.NameCurrentLines(Ambiguous(ticker), literal));
        EquityIssuer stock = authoritativeOwners.SingleOrDefault();
        if (stock == null && !string.Equals(literal, folded, StringComparison.OrdinalIgnoreCase))
        {
            authoritativeOwners = await FindOwners(folded);
            if (authoritativeOwners.Select(candidate => candidate.Id).Distinct().Count() > 1)
                return (null, await repository.NameCurrentLines(Ambiguous(ticker), folded));
            stock = authoritativeOwners.SingleOrDefault();
        }
        stock ??= await repository.GetUsByTicker(normalized);
        if (stock == null && normalized.Contains('.'))
            stock = await repository.GetUsByTicker(normalized.Replace('.', '-'));
        return (stock, null);
    }

    // SEC CIKs appear padded and unpadded, while a surviving filer can also own a predecessor's
    // CIK through SecondaryCiks. Resolve the canonical identity across both fields and fail closed
    // when corrupted ownership maps the same CIK to more than one CommonStock.
    public static async Task<EquityIssuer> GetByCikTolerant(
        this EquityIssuerRepository repository,
        string cik,
        CancellationToken cancellationToken = default
    )
    {
        var validated = CikNormalizer.Validate(cik);
        var canonical = CikNormalizer.Canonicalize(validated);
        if (canonical == null)
            return null;

        var padded = canonical.PadLeft(10, '0');
        var matches = await repository
            .GetCurrentUsListedCompanies()
            .Where(stock =>
                stock.Cik == validated
                || stock.Cik == canonical
                || stock.Cik == padded
                || stock.SecondaryCiks.Contains(validated)
                || stock.SecondaryCiks.Contains(canonical)
                || stock.SecondaryCiks.Contains(padded)
            )
            .Take(2)
            .ToListAsync(cancellationToken);
        return matches.Count == 1 ? matches[0] : null;
    }

    // Returns the subset of the given ids whose CommonStock still exists. Importers
    // re-validate batches against this before insert because a parallel CompanySync can
    // hard-delete a stock after a ticker map is built, and a dangling FK rolls back the
    // whole batch.
    public static Task<HashSet<Guid>> GetExistingIds(
        this EquityIssuerRepository repository,
        IEnumerable<Guid> ids,
        CancellationToken cancellationToken = default
    )
    {
        return repository.GetByIds(ids).Select(s => s.Id).ToHashSetAsync(cancellationToken);
    }

    // Returns the subset of items whose CommonStockId still exists, preserving order.
    // Importers filter each batch through this before insert because a parallel CompanySync
    // can hard-delete a stock after a ticker map is built, and a single dangling FK rolls
    // back the whole batch.
    public static async Task<List<T>> FilterByExistingStocks<T>(
        this EquityIssuerRepository repository,
        List<T> items,
        Func<T, Guid> stockIdSelector,
        CancellationToken cancellationToken = default
    )
    {
        var liveStockIds = await repository.GetExistingIds(
            items.Select(stockIdSelector).Distinct(),
            cancellationToken
        );
        return items.Where(i => liveStockIds.Contains(stockIdSelector(i))).ToList();
    }
}
