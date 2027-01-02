using System.Data;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Data;
using Equibles.EquityMarkets.Data.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.CommonStocks.Repositories;

public class EquityIssuerRepository : BaseRepository<EquityIssuer>
{
    private const string CusipIdentityWriteLockSql =
        "SELECT pg_advisory_xact_lock(1163282519, 7456)";

    // The form of the directory lock each open transaction took first, for whichever repository
    // instance asks next. A transaction that only holds the directory may not ask to write it.
    private static readonly ConditionalWeakTable<IDbContextTransaction, object> LockForms = new();
    private static readonly object DirectoryWrite = new();
    private static readonly object DirectoryHold = new();

    public EquityIssuerRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>
    /// The live stock directory. Historical identities stay stored but do not leak into search,
    /// screeners, workers, or current ticker resolution.
    /// </summary>
    public virtual IQueryable<EquityIssuer> GetCurrentUsDirectory() =>
        GetAll()
            .Where(issuer =>
                issuer.Presentation != null
                && issuer.Presentation.Listing.MarketCountryCode == "US"
                && issuer.Presentation.Listing.Active
            );

    /// <summary>
    /// Companies with a live main US line: every company of <see cref="GetCurrentUsDirectory"/> and those whose home
    /// listing stands in for that line because it is silent (<see cref="UsEquityDirectory.StoodInFor"/>). A US ticker
    /// resolves over this set; read the line itself through <see cref="UsEquityDirectory.MainLine"/>, never as the
    /// presented listing, whose ticker can be another company's US symbol.
    /// </summary>
    public virtual IQueryable<EquityIssuer> GetCurrentUsListedCompanies() =>
        GetAll()
            .Where(issuer =>
                issuer.Presentation != null
                && (
                    issuer.Presentation.Listing.MarketCountryCode == "US"
                        && issuer.Presentation.Listing.Active
                    || issuer.Presentation.Listing.MarketCountryCode != null
                        && issuer.Presentation.Listing.MarketCountryCode != "US"
                        && issuer.Presentation.PreviousListing.MarketCountryCode == "US"
                        && issuer.Presentation.PreviousListing.Active
                )
            );

    /// <summary>
    /// The companies <see cref="GetCurrentUsListedCompanies"/> adds to <see cref="GetCurrentUsDirectory"/>: their home
    /// listing stands in for a live but silent US line. Apart, and naming the
    /// country, so a ticker lookup needs no OR over both listings.
    /// </summary>
    public virtual IQueryable<EquityIssuer> GetHomePresentedUsCompanies() =>
        GetAll()
            .Where(issuer =>
                issuer.Presentation != null
                && issuer.Presentation.Listing.MarketCountryCode != null
                && issuer.Presentation.Listing.MarketCountryCode != "US"
                && issuer.Presentation.PreviousListing.MarketCountryCode == "US"
                && issuer.Presentation.PreviousListing.Active
            );

    /// <summary>The live main US line of each company of <see cref="GetCurrentUsListedCompanies"/>.</summary>
    public IQueryable<EquityListing> GetCurrentUsMainLines()
    {
        var presentations = DbContext.Set<EquityIssuerPresentation>();
        return DbContext
            .Set<EquityListing>()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && listing.Active
                && (
                    presentations.Any(row => row.EquityListingId == listing.Id)
                    || presentations.Any(row =>
                        row.PreviousEquityListingId == listing.Id
                        && row.Listing.MarketCountryCode != null
                        && row.Listing.MarketCountryCode != "US"
                    )
                )
            );
    }

    /// <summary>Companies whose home listing stands in for a silent US line.</summary>
    public IQueryable<Guid> GetStandInPresentationIssuerIds() =>
        DbContext
            .Set<EquityIssuerPresentation>()
            .Where(row =>
                row.Listing.MarketCountryCode != null
                && row.Listing.MarketCountryCode != "US"
                && row.PreviousListing.MarketCountryCode == "US"
            )
            .Select(row => row.EquityIssuerId)
            .OrderBy(id => id);

    /// <summary>
    /// Presentations on a live US line of a company that also holds a line able to present it, of an ordinary share or an
    /// unclassified one, on a market home to that share: what a silent US line gives the company to.
    /// </summary>
    public IQueryable<EquityIssuerPresentation> GetUsPresentationsBesideHomeLines(
        IReadOnlyCollection<string> extendedSessionCodes
    )
    {
        var codes = extendedSessionCodes.ToArray();
        return DbContext
            .Set<EquityIssuerPresentation>()
            .Where(row =>
                row.Listing.MarketCountryCode == "US"
                && row.Listing.Active
                && row.Listing.Security.SecurityType != EquitySecurityKind.ExchangeTradedFund
                && row.Listing.Security.SecurityType != EquitySecurityKind.ExchangeTradedNote
                && DbContext
                    .Set<EquityListing>()
                    .Where(CanPresent(codes))
                    .Where(EquityHomeMarket.HomeListing())
                    .Any(listing =>
                        listing.Security.EquityIssuerId == row.EquityIssuerId
                        && listing.MarketCountryCode != "US"
                        && (
                            listing.Security.SecurityType == EquitySecurityKind.Unknown
                            || listing.Security.SecurityType == EquitySecurityKind.OrdinaryShare
                        )
                    )
            );
    }

    /// <summary>
    /// The live stock directory across every market: an issuer whose presentation listing is
    /// active and is either a US listing or a venue listing a directory adapter verified. An
    /// exchange-traded fund or note is a listed product, not a company, so company lanes and
    /// stock surfaces never read one; its listings still price through the venue claims.
    /// </summary>
    public virtual IQueryable<EquityIssuer> GetCurrentDirectory() =>
        GetAll()
            .Where(issuer =>
                issuer.Presentation != null
                && issuer.Presentation.Listing.Active
                && (
                    issuer.Presentation.Listing.MarketCountryCode == "US"
                    || issuer.Presentation.Listing.IdentityState == EquityIdentityState.Verified
                        && !EquityMarketCatalog.CodesAwaitingPrices.Contains(
                            issuer.Presentation.Listing.MarketIdentifierCode
                        )
                )
                && issuer.Presentation.Listing.Security.SecurityType
                    != EquitySecurityKind.ExchangeTradedFund
                && issuer.Presentation.Listing.Security.SecurityType
                    != EquitySecurityKind.ExchangeTradedNote
            );

    /// <summary>
    /// Days a US line counts as exchange-listed after SEC's ticker directory last listed it on an exchange; a capture
    /// that drops a listed row for a day must not move the company's page.
    /// </summary>
    public const int ExchangeListingGraceDays = 7;

    /// <summary>
    /// Companies that show the public a venue listing instead of their US presentation line: within
    /// <see cref="ExchangeListingGraceDays"/> of its newest capture, SEC's ticker directory has listed neither the filer nor
    /// that line's ticker on an exchange (it is quoted over the counter, or no longer listed), and the company holds a verified listing on its home
    /// market (<see cref="EquityHomeMarket.HomeListing"/>). The window
    /// is anchored on the directory's newest capture, so a stalled capture freezes the answer, and an empty directory proves
    /// nothing, so every company then keeps its US page. Computed, never stored: lanes keep reading the US presentation line.
    /// A company whose stored presentation is already the home listing standing in for a silent US line answers with that
    /// listing, whatever the directory says, so its US address and its page never disagree. One its US line took back by
    /// trading again (<see cref="EquityIssuerPresentation.SilentUsMovedOn"/>) keeps its US page for the same reason.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, EquityVenuePresentation>> GetVenuePresentations(
        CancellationToken cancellationToken = default
    )
    {
        var standIns = await DbContext
            .Set<EquityIssuerPresentation>()
            .AsNoTracking()
            .Where(row =>
                row.Listing.MarketCountryCode != null
                && row.Listing.MarketCountryCode != "US"
                && row.Listing.Active
                && row.PreviousListing.MarketCountryCode == "US"
                && row.PreviousListing.Active
            )
            .Select(row => new EquityVenuePresentation(
                row.EquityIssuerId,
                row.EquityListingId,
                row.Listing.MarketIdentifierCode,
                row.Listing.MarketCountryCode,
                row.Listing.Ticker,
                row.PreviousListing.Ticker
            ))
            .ToDictionaryAsync(row => row.IssuerId, cancellationToken);
        var home = EquityHomeMarket.HomeListing();
        var candidates = await GetAll()
            .AsNoTracking()
            .Where(issuer =>
                issuer.Cik != null
                && issuer.Presentation != null
                && issuer.Presentation.Listing.MarketCountryCode == "US"
                && issuer.Presentation.Listing.Active
                && issuer.Presentation.SilentUsMovedOn == null
                && issuer.Presentation.Listing.Security.SecurityType
                    != EquitySecurityKind.ExchangeTradedFund
                && issuer.Presentation.Listing.Security.SecurityType
                    != EquitySecurityKind.ExchangeTradedNote
            )
            .SelectMany(issuer =>
                issuer
                    .Securities.SelectMany(security => security.Listings)
                    .AsQueryable()
                    .Where(home)
                    .Where(listing =>
                        listing.MarketCountryCode != "US"
                        && listing.Active
                        && listing.IsDirectoryListed
                        && listing.IdentityState == EquityIdentityState.Verified
                        && !EquityMarketCatalog.CodesAwaitingPrices.Contains(
                            listing.MarketIdentifierCode
                        )
                    )
                    .Select(listing => new
                    {
                        IssuerId = issuer.Id,
                        issuer.Cik,
                        UsTicker = issuer.Presentation.Listing.Ticker,
                        SameSecurity = listing.EquitySecurityId
                            == issuer.Presentation.Listing.EquitySecurityId,
                        IssuingCountry = listing.Security.Isin != null
                            && listing.Security.Isin.Substring(0, 2) == listing.MarketCountryCode,
                        ListingId = listing.Id,
                        listing.MarketIdentifierCode,
                        listing.MarketCountryCode,
                        listing.Ticker,
                    })
            )
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
            return standIns;
        var onExchange = await GetUsExchangeListed(
            candidates
                .Select(candidate => (candidate.IssuerId, candidate.Cik, candidate.UsTicker))
                .ToList(),
            cancellationToken
        );
        if (onExchange == null)
            return standIns;
        // The listing of the US line's own share class comes first, then one in its ISIN's own country; MIC and ticker only
        // break ties, so the answer never moves with a day's trading.
        return candidates
            .Where(candidate => !onExchange.Contains(candidate.IssuerId))
            .GroupBy(candidate => candidate.IssuerId)
            .Select(group =>
                group
                    .OrderByDescending(candidate => candidate.SameSecurity)
                    .ThenByDescending(candidate => candidate.IssuingCountry)
                    .ThenBy(candidate => candidate.MarketIdentifierCode, StringComparer.Ordinal)
                    .ThenBy(candidate => candidate.Ticker, StringComparer.Ordinal)
                    .First()
            )
            .ToDictionary(
                candidate => candidate.IssuerId,
                candidate => new EquityVenuePresentation(
                    candidate.IssuerId,
                    candidate.ListingId,
                    candidate.MarketIdentifierCode,
                    candidate.MarketCountryCode,
                    candidate.Ticker,
                    candidate.UsTicker
                )
            )
            .Concat(standIns)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>
    /// The given companies whose own US line, by CIK and ticker, SEC's directory first listed after <paramref name="since"/>,
    /// on any market. The directory's first capture found every line at once, so a line first seen on that day has no known
    /// age; neither has one the directory never listed. Neither is new.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> GetNewUsLines(
        IReadOnlyCollection<(Guid IssuerId, string Cik, string UsTicker)> companies,
        DateOnly since,
        CancellationToken cancellationToken = default
    )
    {
        var ciks = companies
            .Select(company => company.Cik)
            .Where(cik => cik != null)
            .Distinct()
            .ToList();
        if (ciks.Count == 0)
            return new HashSet<Guid>();
        var observations = DbContext.Set<SecTickerDirectoryObservation>().AsNoTracking();
        var firstCapture = await observations.MinAsync(
            observation => (DateOnly?)observation.FirstObservedOn,
            cancellationToken
        );
        var firstSeen = (
            await observations
                .Where(observation => ciks.Contains(observation.Cik))
                .Select(observation => new
                {
                    observation.Cik,
                    observation.Ticker,
                    observation.FirstObservedOn,
                })
                .ToListAsync(cancellationToken)
        ).GroupBy(row => (row.Cik, row.Ticker)).ToDictionary(group => group.Key, group => group.Min(row => row.FirstObservedOn));
        return companies
            .Where(company =>
                firstSeen.TryGetValue(
                    (company.Cik, TickerNormalizer.NormalizeIdentity(company.UsTicker)),
                    out var first
                )
                && first > since
                && first > firstCapture
            )
            .Select(company => company.IssuerId)
            .ToHashSet();
    }

    /// <summary>
    /// The given companies whose filer or main US ticker SEC's directory listed on an exchange within
    /// <see cref="ExchangeListingGraceDays"/> of its newest capture, or null while the directory is empty and proves nothing.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> GetUsExchangeListed(
        IReadOnlyCollection<(Guid IssuerId, string Cik, string UsTicker)> companies,
        CancellationToken cancellationToken = default
    )
    {
        var observations = DbContext.Set<SecTickerDirectoryObservation>().AsNoTracking();
        var newest = await observations.MaxAsync(
            observation => (DateOnly?)observation.LastObservedOn,
            cancellationToken
        );
        if (newest == null)
            return null;
        var ciks = companies
            .Select(company => company.Cik)
            .Where(cik => cik != null)
            .Distinct()
            .ToList();
        var tickers = companies
            .Select(company => TickerNormalizer.NormalizeIdentity(company.UsTicker))
            .Where(ticker => ticker != null)
            .Distinct()
            .ToList();
        var since = newest.Value.AddDays(-ExchangeListingGraceDays);
        var exchangeRows = await observations
            .Where(observation =>
                observation.Exchange != SecTickerDirectoryObservation.OverTheCounter
                && observation.LastObservedOn >= since
                && (ciks.Contains(observation.Cik) || tickers.Contains(observation.Ticker))
            )
            .Select(observation => new { observation.Cik, observation.Ticker })
            .ToListAsync(cancellationToken);
        // Any exchange row counts: one for another of the filer's tickers (SEC can list the OTC symbol first
        // and the NYSE one second), or one for the US ticker under a CIK the issuer does not store.
        var listedCiks = exchangeRows.Select(row => row.Cik).ToHashSet(StringComparer.Ordinal);
        var listedTickers = exchangeRows
            .Select(row => row.Ticker)
            .ToHashSet(StringComparer.Ordinal);
        return companies
            .Where(company =>
                company.Cik != null && listedCiks.Contains(company.Cik)
                || listedTickers.Contains(
                    TickerNormalizer.NormalizeIdentity(company.UsTicker) ?? ""
                )
            )
            .Select(company => company.IssuerId)
            .ToHashSet();
    }

    /// <summary>
    /// Companies whose presented line the directory's presentation rule would move, in Id order: a withdrawn or
    /// unverified non-US line of a company with no CIK beside a line that can present it, an extended-session line
    /// beside a regular line of its own share, or a line quoted outside its market's currency beside a line of its own
    /// share quoted in its market's currency in the same country or the share's ISIN country
    /// (<paramref name="marketCurrencies"/> maps each catalog venue code to its market's currency), or a preferred share
    /// of a company with no CIK beside its only ordinary line on the same country's markets that the ordinary share
    /// presents (<paramref name="ordinaryPresentedCodes"/> are their venue codes). It only nominates;
    /// the caller re-reads each company under the directory lock before moving anything.
    /// </summary>
    public IQueryable<Guid> GetReplaceablePresentationIssuerIds(
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies = null,
        IReadOnlyCollection<string> ordinaryPresentedCodes = null
    )
    {
        var codes = extendedSessionCodes.ToArray();
        var presentedAbroad = DbContext
            .Set<EquityIssuer>()
            .Where(issuer =>
                issuer.Presentation != null
                && issuer.Presentation.Listing.MarketCountryCode != null
                && issuer.Presentation.Listing.MarketCountryCode != "US"
            );
        var healthy = presentedAbroad.Where(issuer =>
            issuer.Presentation.Listing.Active
            && issuer.Presentation.Listing.IsDirectoryListed
            && issuer.Presentation.Listing.IdentityState == EquityIdentityState.Verified
        );
        var broken = presentedAbroad
            .Where(issuer =>
                !issuer.Presentation.Listing.Active
                || !issuer.Presentation.Listing.IsDirectoryListed
                || issuer.Presentation.Listing.IdentityState != EquityIdentityState.Verified
            )
            .Where(issuer => issuer.Cik == null)
            .Where(issuer =>
                issuer.Securities.Any(security =>
                    security.SecurityType != EquitySecurityKind.ExchangeTradedFund
                    && security.SecurityType != EquitySecurityKind.ExchangeTradedNote
                    && security.Listings.AsQueryable().Any(CanPresent(codes))
                )
            );
        var extendedSession = healthy
            .Where(issuer => codes.Contains(issuer.Presentation.Listing.MarketIdentifierCode))
            .Where(issuer =>
                issuer.Presentation.Listing.Security.SecurityType
                    != EquitySecurityKind.ExchangeTradedFund
                && issuer.Presentation.Listing.Security.SecurityType
                    != EquitySecurityKind.ExchangeTradedNote
            )
            .Where(issuer =>
                issuer.Presentation.Listing.Security.Listings.AsQueryable().Any(CanPresent(codes))
            );
        var baseQuery = broken
            .Select(issuer => issuer.Id)
            .Union(extendedSession.Select(issuer => issuer.Id));
        if (ordinaryPresentedCodes is { Count: > 0 })
        {
            var ordinaryCodes = ordinaryPresentedCodes.ToArray();
            baseQuery = baseQuery.Union(
                healthy
                    .Where(issuer =>
                        issuer.Cik == null
                        && !codes.Contains(issuer.Presentation.Listing.MarketIdentifierCode)
                        && ordinaryCodes.Contains(issuer.Presentation.Listing.MarketIdentifierCode)
                        && issuer.Presentation.Listing.Security.SecurityType
                            == EquitySecurityKind.PreferredShare
                    )
                    .Where(issuer =>
                        DbContext
                            .Set<EquityListing>()
                            .Where(CanPresent(codes))
                            .Count(listing =>
                                listing.Security.EquityIssuerId == issuer.Id
                                && listing.Security.SecurityType == EquitySecurityKind.OrdinaryShare
                                && listing.MarketCountryCode
                                    == issuer.Presentation.Listing.MarketCountryCode
                                && ordinaryCodes.Contains(listing.MarketIdentifierCode)
                            ) == 1
                    )
                    .Select(issuer => issuer.Id)
            );
        }
        if (marketCurrencies is not { Count: > 0 })
            return baseQuery.OrderBy(id => id);

        var cataloguedCodes = marketCurrencies.Keys.ToArray();
        // A venue code and its market's currency, joined so one array comparison tests the pair.
        var inMarketCurrency = marketCurrencies
            .Select(pair => pair.Key + CodeCurrencySeparator + pair.Value)
            .ToArray();
        var foreignCurrency = healthy
            .Where(issuer =>
                !codes.Contains(issuer.Presentation.Listing.MarketIdentifierCode)
                && issuer.Presentation.Listing.TradingCurrency != null
                && cataloguedCodes.Contains(issuer.Presentation.Listing.MarketIdentifierCode)
                && !inMarketCurrency.Contains(
                    issuer.Presentation.Listing.MarketIdentifierCode
                        + CodeCurrencySeparator
                        + issuer.Presentation.Listing.TradingCurrency
                )
            )
            .Where(issuer =>
                issuer.Presentation.Listing.Security.SecurityType
                    != EquitySecurityKind.ExchangeTradedFund
                && issuer.Presentation.Listing.Security.SecurityType
                    != EquitySecurityKind.ExchangeTradedNote
            )
            .Where(issuer =>
                issuer
                    .Presentation.Listing.Security.Listings.AsQueryable()
                    .Where(CanPresent(codes))
                    .Any(listing =>
                        (
                            listing.MarketCountryCode
                                == issuer.Presentation.Listing.MarketCountryCode
                            || listing.Security.Isin != null
                                && listing.Security.Isin.Substring(0, 2)
                                    == listing.MarketCountryCode
                        )
                        && inMarketCurrency.Contains(
                            listing.MarketIdentifierCode
                                + CodeCurrencySeparator
                                + listing.TradingCurrency
                        )
                    )
            );
        return baseQuery.Union(foreignCurrency.Select(issuer => issuer.Id)).OrderBy(id => id);
    }

    private const string CodeCurrencySeparator = "|";

    /// <summary>
    /// Companies with no CIK presented by a healthy, regular-session non-US line that hold another line able to present
    /// them on the same market: the ones <c>EquityPresentationRule.Busier</c> weighs by trading.
    /// </summary>
    public IQueryable<Guid> GetSharedMarketPresentationIssuerIds(
        IReadOnlyCollection<string> extendedSessionCodes
    )
    {
        var codes = extendedSessionCodes.ToArray();
        return DbContext
            .Set<EquityIssuer>()
            .Where(issuer =>
                issuer.Cik == null
                && issuer.Presentation != null
                && issuer.Presentation.Listing.MarketCountryCode != null
                && issuer.Presentation.Listing.MarketCountryCode != "US"
                && issuer.Presentation.Listing.Active
                && issuer.Presentation.Listing.IsDirectoryListed
                && issuer.Presentation.Listing.IdentityState == EquityIdentityState.Verified
                && !codes.Contains(issuer.Presentation.Listing.MarketIdentifierCode)
            )
            .Where(issuer =>
                issuer.Securities.Any(security =>
                    security.SecurityType != EquitySecurityKind.ExchangeTradedFund
                    && security.SecurityType != EquitySecurityKind.ExchangeTradedNote
                    && security
                        .Listings.AsQueryable()
                        .Where(CanPresent(codes))
                        .Any(listing =>
                            listing.Id != issuer.Presentation.EquityListingId
                            && listing.MarketCountryCode
                                == issuer.Presentation.Listing.MarketCountryCode
                        )
                )
            )
            .Select(issuer => issuer.Id)
            .OrderBy(id => id);
    }

    // Keep Canadian receipts out of the bounded replacement batch so issuers with no eligible line cannot fill it.
    private static Expression<Func<EquityListing, bool>> CanPresent(string[] codes) =>
        listing =>
            listing.Active
            && listing.IsDirectoryListed
            && !listing.IsSecondLine
            && (
                listing.MarketCountryCode != "CA"
                || listing.Security.SecurityType != EquitySecurityKind.DepositaryReceipt
            )
            && listing.IdentityState == EquityIdentityState.Verified
            && !codes.Contains(listing.MarketIdentifierCode);

    public virtual IQueryable<EquityIssuer> GetCurrentDirectoryByIds(IEnumerable<Guid> ids) =>
        GetCurrentDirectory().Where(issuer => ids.Contains(issuer.Id));

    public virtual async Task<EquityIssuer> GetCurrentDirectoryIssuer(params object[] key)
    {
        EquityIssuer issuer = await Get(key);
        return IsCurrentDirectoryIssuer(issuer) ? issuer : null;
    }

    // The in-memory twin of GetCurrentDirectory for an already loaded issuer graph.
    public static bool IsCurrentDirectoryIssuer(EquityIssuer issuer) =>
        issuer?.Presentation?.Listing is { Active: true } listing
        && (
            listing.MarketCountryCode == "US"
            || listing.IdentityState == EquityIdentityState.Verified
                && !EquityMarketCatalog.CodesAwaitingPrices.Contains(listing.MarketIdentifierCode)
        )
        && listing.Security
            is not {
                SecurityType: EquitySecurityKind.ExchangeTradedFund
                    or EquitySecurityKind.ExchangeTradedNote
            };

    public IQueryable<EquityIssuerSourceIdentifier> GetSourceIdentifiers() =>
        DbContext.Set<EquityIssuerSourceIdentifier>();

    public void AddSourceIdentifier(EquityIssuerSourceIdentifier identifier) =>
        DbContext.Set<EquityIssuerSourceIdentifier>().Add(identifier);

    public IQueryable<EquitySecuritySourceIdentifier> GetSecurityIdentifiers() =>
        DbContext.Set<EquitySecuritySourceIdentifier>();

    public void AddSecurityIdentifier(EquitySecuritySourceIdentifier identifier) =>
        DbContext.Set<EquitySecuritySourceIdentifier>().Add(identifier);

    public IQueryable<EquityListingSourceIdentifier> GetListingIdentifiers() =>
        DbContext.Set<EquityListingSourceIdentifier>();

    public void AddListingIdentifier(EquityListingSourceIdentifier identifier) =>
        DbContext.Set<EquityListingSourceIdentifier>().Add(identifier);

    public IQueryable<EquitySecurity> GetSecurities() =>
        GetAll().SelectMany(issuer => issuer.Securities);

    /// <summary>
    /// US-listed securities that hold their ISIN by their CUSIP: the ISIN embeds the security's own CUSIP or, when it has
    /// none, the CUSIP claimed on one of its active US tickers. No US listing is ever verified against a venue directory,
    /// so this is what states that a US security is the instrument its ISIN names.
    /// </summary>
    public IQueryable<EquitySecurity> GetSecuritiesHoldingIsinByCusip()
    {
        var claims = GetListedCusips();
        return GetSecurities()
            .Where(row =>
                row.Isin != null
                && row.Isin.Length == 12
                && row.Listings.Any(listing => listing.Active && listing.MarketCountryCode == "US")
                && (
                    row.Cusip != null && row.Isin.Substring(2, 9) == row.Cusip
                    || row.Cusip == null
                        && claims.Any(claim =>
                            claim.EquityIssuerId == row.EquityIssuerId
                            && claim.Cusip == row.Isin.Substring(2, 9)
                            && row.Listings.Any(listing =>
                                listing.Active
                                && listing.MarketCountryCode == "US"
                                && listing.Ticker == claim.ListedTicker
                            )
                        )
                )
            );
    }

    /// <summary>
    /// The securities a second line may join on a market with these venue codes: company shares held elsewhere by a line
    /// their directory still lists that is no second line itself. Outside the US that line is verified; in the US the
    /// security holds its ISIN by its CUSIP (<see cref="GetSecuritiesHoldingIsinByCusip"/>).
    /// </summary>
    public IQueryable<EquitySecurity> GetSecondLineAnchors(
        IReadOnlyCollection<string> marketIdentifierCodes
    )
    {
        var codes = marketIdentifierCodes.ToArray();
        var kinds = EquitySecondLineAnchorKinds.All.ToArray();
        // Asked per security, not as a set of ids, so a read of one ISIN never builds the whole US universe.
        var heldByCusip = GetSecuritiesHoldingIsinByCusip();
        return GetSecurities()
            .Where(security =>
                security.Isin != null
                && kinds.Contains(security.SecurityType)
                && (
                    security.Listings.Any(listing =>
                        listing.Active
                        && listing.IsDirectoryListed
                        && !listing.IsSecondLine
                        && listing.IdentityState == EquityIdentityState.Verified
                        && listing.MarketCountryCode != "US"
                        && !codes.Contains(listing.MarketIdentifierCode)
                    )
                    || security.Listings.Any(listing =>
                        listing.Active
                        && listing.IsDirectoryListed
                        && !listing.IsSecondLine
                        && listing.MarketCountryCode == "US"
                    ) && heldByCusip.Any(held => held.Id == security.Id)
                )
            );
    }

    /// <summary>Every listing row, active or withdrawn, read straight from its table.</summary>
    public IQueryable<EquityListing> GetListings() => DbContext.Set<EquityListing>();

    /// <summary>Every US listing under a ticker, whoever its company is, with the recorded dates of its hold on it.</summary>
    public IQueryable<UsTickerHolder> GetUsTickerHolders(string ticker)
    {
        var starts = DbContext.Set<EquityListingSymbolStart>();
        var former = DbContext.Set<EquityListingFormerSymbol>();
        var issuerAliases = DbContext.Set<EquityIssuerTickerAlias>();
        return GetListings()
            .Where(listing => listing.MarketCountryCode == "US" && listing.Ticker == ticker)
            .Select(listing => new UsTickerHolder(
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Active,
                listing.ListedOn,
                listing.DelistedOn,
                starts
                    .Where(start => start.EquityListingId == listing.Id && start.Ticker == ticker)
                    .Max(start => (DateOnly?)start.StartsOn),
                listing.TickerAliases.Any(alias => alias.Ticker != ticker)
                    || former.Any(symbol => symbol.EquityListingId == listing.Id)
                    // A company's recorded former ticker was its presented line's.
                    || listing.Presentation != null
                        && issuerAliases.Any(alias =>
                            alias.EquityIssuerId == listing.Security.EquityIssuerId
                            && alias.Ticker != ticker
                        )
            ));
    }

    /// <summary>Every recorded symbol of a listing, read straight from its table.</summary>
    public IQueryable<EquityListingTickerAlias> GetListingTickerAliases() =>
        DbContext.Set<EquityListingTickerAlias>();

    /// <summary>
    /// The lines an exchange replaced with a new ISIN under another symbol. Only symbol resolution
    /// reads them (<see cref="Extensions.ListingSymbolResolutionExtensions"/>): they are no recorded
    /// symbol of the listing they name, so an import, a price or an identity read never joins them.
    /// </summary>
    public IQueryable<EquityListingSuccession> GetListingSuccessions() =>
        DbContext.Set<EquityListingSuccession>();

    public void AddListingSuccession(EquityListingSuccession succession) =>
        DbContext.Set<EquityListingSuccession>().Add(succession);

    public void RemoveListingSuccession(EquityListingSuccession succession) =>
        DbContext.Set<EquityListingSuccession>().Remove(succession);

    /// <summary>
    /// Another issuer's U.S. listings that hold a retired listing's symbol: active, retired without
    /// a known date, or retired on or after the retired listing's own delisting date. A price feed
    /// serves a bare U.S. symbol as its current holder's series, so while such a claim exists no fetch of
    /// that symbol is the retired listing's own history.
    /// </summary>
    public IQueryable<EquityListing> GetForeignSymbolClaims(
        Guid retiredIssuerId,
        string ticker,
        DateOnly retiredOn
    ) =>
        GetSecurities()
            .SelectMany(security => security.Listings)
            .Where(claim =>
                claim.MarketCountryCode == "US"
                && claim.Ticker == ticker
                && claim.Security.EquityIssuerId != retiredIssuerId
                && (claim.Active || claim.DelistedOn == null || claim.DelistedOn >= retiredOn)
            );

    public override IQueryable<EquityIssuer> GetAll() =>
        base.GetAll()
            .Include(issuer => issuer.Presentation)
                .ThenInclude(presentation => presentation.Listing)
                    .ThenInclude(listing => listing.Security)
            .Include(issuer => issuer.Securities)
                .ThenInclude(security => security.Listings);

    /// <summary>
    /// Serializes the rare cross-table CUSIP identity writes. PostgreSQL cannot express one
    /// unique constraint across CommonStock, CommonStockCusipAlias and CommonStockListedCusip,
    /// so every writer takes this transaction-scoped database lock before checking ownership.
    /// Returns the transaction when this call created it; callers commit only that transaction.
    /// </summary>
    public async Task<IDbContextTransaction> BeginCusipIdentityWrite(
        CancellationToken cancellationToken = default
    )
    {
        if (!DbContext.Database.IsRelational())
        {
            return null;
        }

        IDbContextTransaction ownedTransaction = null;
        if (DbContext.Database.CurrentTransaction == null)
        {
            ownedTransaction = await DbContext.Database.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken
            );
        }

        await DbContext.Database.ExecuteSqlRawAsync(CusipIdentityWriteLockSql, cancellationToken);
        return ownedTransaction;
    }

    /// <summary>
    /// Takes the directory alone, for a transaction that changes directory identity or may come to.
    /// Returns the transaction when this call created it; callers commit only that transaction.
    /// </summary>
    public virtual async Task<IDbContextTransaction> BeginDirectoryIdentityWrite(
        CancellationToken cancellationToken = default
    )
    {
        if (DbContext == null || !DbContext.Database.IsRelational())
            return null;
        var owned = await JoinDirectoryTransaction(DirectoryWrite, cancellationToken);
        await DbContext.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(1163282519, 7457)",
            cancellationToken
        );
        return owned;
    }

    /// <summary>
    /// Holds the directory still for a writer that only keys its own rows by a listing. Holders run
    /// beside each other, while <see cref="BeginDirectoryIdentityWrite"/> waits for all of them and
    /// they wait for it. Holders do not exclude each other, so lock the issuer row before any read
    /// the write depends on. A transaction that may come to change directory identity takes the
    /// write lock from its start: two holders asking for it would each wait for the other, so a
    /// holder that asks is refused.
    /// </summary>
    public virtual async Task<IDbContextTransaction> BeginDirectoryIdentityHold(
        CancellationToken cancellationToken = default
    )
    {
        if (DbContext == null || !DbContext.Database.IsRelational())
            return null;
        var owned = await JoinDirectoryTransaction(DirectoryHold, cancellationToken);
        await DbContext.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock_shared(1163282519, 7457)",
            cancellationToken
        );
        return owned;
    }

    /// <summary>
    /// Holds the directory still and locks one issuer's row, in one round trip. The row is locked
    /// by a statement of its own, because <see cref="GetForUpdate"/> locks and joins in one
    /// statement and a statement that waited still joins the rows it saw before the wait.
    /// </summary>
    public virtual async Task<IDbContextTransaction> BeginDirectoryIdentityHold(
        Guid issuerId,
        CancellationToken cancellationToken = default
    )
    {
        if (DbContext == null || !DbContext.Database.IsRelational())
            return null;
        var owned = await JoinDirectoryTransaction(DirectoryHold, cancellationToken);
        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT pg_advisory_xact_lock_shared(1163282519, 7457);
            SELECT 1 FROM "EquityIssuer" WHERE "Id" = {issuerId} FOR NO KEY UPDATE
            """,
            cancellationToken
        );
        return owned;
    }

    private async Task<IDbContextTransaction> JoinDirectoryTransaction(
        object form,
        CancellationToken cancellationToken
    )
    {
        var owned =
            DbContext.Database.CurrentTransaction == null
                ? await DbContext.Database.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted,
                    cancellationToken
                )
                : null;
        var first = LockForms.GetValue(DbContext.Database.CurrentTransaction, _ => form);
        if (form == DirectoryWrite && first == DirectoryHold)
            throw new InvalidOperationException(
                "This transaction only holds the directory, and upgrading that lock can deadlock "
                    + $"with another holder; start it with {nameof(BeginDirectoryIdentityWrite)}."
            );
        return owned;
    }

    public Task LockIssuerForDirectoryWrite(
        Guid issuerId,
        CancellationToken cancellationToken = default
    ) =>
        DbContext == null || !DbContext.Database.IsRelational()
            ? Task.CompletedTask
            : DbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"EquityIssuer\" WHERE \"Id\" = {issuerId} FOR NO KEY UPDATE",
                cancellationToken
            );

    /// <summary>
    /// Locks a batch of issuer rows with one set-based FOR NO KEY UPDATE, in Id order. A caller
    /// that already holds the directory-identity advisory lock needs no reload, and one statement
    /// avoids the per-row helper's change detection over every tracked entity.
    /// </summary>
    public Task LockIssuersForNoKeyUpdate(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    )
    {
        if (issuerIds == null || issuerIds.Count == 0)
            return Task.CompletedTask;
        if (DbContext == null || !DbContext.Database.IsRelational())
            return Task.CompletedTask;
        if (DbContext.Database.CurrentTransaction == null)
            throw new InvalidOperationException(
                $"{nameof(LockIssuersForNoKeyUpdate)} requires an active transaction"
            );
        var ids = issuerIds.ToArray();
        return DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"EquityIssuer\" WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR NO KEY UPDATE",
            cancellationToken
        );
    }

    /// <summary>
    /// Locks the issuer's row and brings its tracked year end, and the stamp that says where it came from, up to what
    /// is stored: the facts import can have filled a blank one in since the issuer was read. Every other pending change
    /// stays. Returns the transaction when this call created it; callers commit only that transaction.
    /// </summary>
    public virtual async Task<IDbContextTransaction> BeginFiscalYearEndWrite(
        EquityIssuer issuer,
        CancellationToken cancellationToken = default
    )
    {
        if (DbContext == null || !DbContext.Database.IsRelational())
            return null;
        var owned =
            DbContext.Database.CurrentTransaction == null
                ? await DbContext.Database.BeginTransactionAsync(
                    IsolationLevel.ReadCommitted,
                    cancellationToken
                )
                : null;
        try
        {
            await LockIssuersForNoKeyUpdate([issuer.Id], cancellationToken);
            // A statement of its own: one that waited for the lock would still read the row it saw before the wait.
            var stored = await GetDbSet()
                .AsNoTracking()
                .Where(row => row.Id == issuer.Id)
                .Select(row => new
                {
                    row.FiscalYearEndMonth,
                    row.FiscalYearEndDay,
                    row.FiscalYearEndMonthChangedAt,
                    row.FiscalYearEndMonthBeforeChange,
                })
                .FirstOrDefaultAsync(cancellationToken);
            var entry = DbContext.Entry(issuer);
            if (stored != null && entry.State is EntityState.Unchanged or EntityState.Modified)
            {
                Refresh(entry.Property(row => row.FiscalYearEndMonth), stored.FiscalYearEndMonth);
                Refresh(entry.Property(row => row.FiscalYearEndDay), stored.FiscalYearEndDay);
                Refresh(
                    entry.Property(row => row.FiscalYearEndMonthChangedAt),
                    stored.FiscalYearEndMonthChangedAt
                );
                Refresh(
                    entry.Property(row => row.FiscalYearEndMonthBeforeChange),
                    stored.FiscalYearEndMonthBeforeChange
                );
            }
            return owned;
        }
        catch
        {
            if (owned != null)
                await owned.DisposeAsync();
            throw;
        }

        static void Refresh<T>(PropertyEntry<EquityIssuer, T> property, T stored)
        {
            property.CurrentValue = stored;
            property.OriginalValue = stored;
            property.IsModified = false;
        }
    }

    /// <summary>
    /// The company while its main US line is live (<see cref="UsEquityDirectory.MainLine"/>), its home listing presenting it
    /// or not.
    /// </summary>
    public virtual async Task<EquityIssuer> GetCurrentUsDirectoryIssuer(params object[] key)
    {
        EquityIssuer stock = await Get(key);
        return UsEquityDirectory.MainLine(stock) is { MarketCountryCode: "US", Active: true }
            ? stock
            : null;
    }

    public override Task<EquityIssuer> Get(params object[] key) =>
        GetAll().FirstOrDefaultAsync(issuer => issuer.Id == (Guid)key.Single());

    /// <summary>
    /// Issuer rows without the listing graph <see cref="GetAll"/> loads, for a bulk write to the
    /// issuer's own columns.
    /// </summary>
    public IQueryable<EquityIssuer> GetIssuerRows() => GetDbSet();

    public IQueryable<EquityIssuer> GetByIds(IEnumerable<Guid> ids) =>
        GetAll().Where(stock => ids.Contains(stock.Id));

    /// <param name="includeInactive">
    /// When true, retained delisted identities (<c>Active == false</c>) are searched too —
    /// for operator surfaces that must audit what a delisting sync retired. Reader-facing
    /// surfaces keep the default active-only universe.
    /// </param>
    public IQueryable<EquityIssuer> Search(string search, bool includeInactive = false)
    {
        var query = includeInactive ? GetAll() : GetCurrentUsListedCompanies();

        if (string.IsNullOrEmpty(search))
        {
            return query.OrderBy(c => UsEquityDirectory.MainLine(c).Ticker);
        }

        foreach (var word in search.Split(" "))
        {
            // Escape LIKE metacharacters so a typed '_' or '%' matches literally
            // rather than behaving as a wildcard.
            var pattern = LikePattern.Contains(word);
            query = query.Where(c =>
                EF.Functions.ILike(
                    UsEquityDirectory.MainLine(c).Ticker,
                    pattern,
                    LikePattern.EscapeChar
                )
                || EF.Functions.ILike(c.Name, pattern, LikePattern.EscapeChar)
                || c.NameAliases.Any(name =>
                    EF.Functions.ILike(name, pattern, LikePattern.EscapeChar)
                )
                // Every symbol a US directory states for the company finds it (a class ticker such
                // as BAC-PB), not only its main listing; the description is the company's own text.
                || c.Securities.Any(security =>
                    security.Listings.Any(listing =>
                        listing.MarketCountryCode == "US"
                        && (
                            includeInactive
                            || listing.IsDirectoryListed
                            || listing.IsReferenceListed
                        )
                        && EF.Functions.ILike(listing.Ticker, pattern, LikePattern.EscapeChar)
                    )
                )
                || EF.Functions.ILike(c.Industry.Name, pattern, LikePattern.EscapeChar)
            );
        }

        // Rank an exact ticker hit to the very top, then ticker prefix hits, ahead of the
        // alphabetical fallback — so a typed symbol (e.g. "ARE") leads its group instead of
        // sorting past a per-group result cap alphabetically (ARE would otherwise fall behind
        // ABXXF/ACHC/…). Both comparisons run through ILike so they stay case-insensitive and
        // metacharacter-safe like the filter above; ordering by the boolean puts matches first.
        var exact = LikePattern.Escape(search.Trim());
        var prefix = LikePattern.StartsWith(search.Trim());
        return query
            .OrderByDescending(c =>
                EF.Functions.ILike(
                    UsEquityDirectory.MainLine(c).Ticker,
                    exact,
                    LikePattern.EscapeChar
                )
            )
            .ThenByDescending(c =>
                EF.Functions.ILike(
                    UsEquityDirectory.MainLine(c).Ticker,
                    prefix,
                    LikePattern.EscapeChar
                )
            )
            .ThenBy(c => UsEquityDirectory.MainLine(c).Ticker);
    }

    public async Task<EquityIssuer> GetByCik(string cik)
    {
        return await GetAll().FirstOrDefaultAsync(cs => cs.Cik == cik);
    }

    public async Task<EquityIssuer> GetByName(string name)
    {
        return await GetCurrentUsListedCompanies()
            .FirstOrDefaultAsync(cs => cs.Name.ToLower() == name.ToLower());
    }

    public IQueryable<EquityIssuer> GetByCiks(IEnumerable<string> ciks)
    {
        return GetAll().Where(cs => ciks.Contains(cs.Cik));
    }

    /// <summary>
    /// Returns the stock whose primary <c>Cik</c> equals <paramref name="cik"/>, or whose
    /// <c>SecondaryCiks</c> contains it. Primary matches are preferred so lookups remain
    /// deterministic when a subsidiary CIK is attached to a parent that's also queryable
    /// by its own primary CIK.
    /// </summary>
    public async Task<EquityIssuer> GetByAnyCik(string cik)
    {
        return await GetAll()
            .Where(cs => cs.Cik == cik || cs.SecondaryCiks.Contains(cik))
            .OrderBy(cs => cs.Cik == cik ? 0 : 1)
            .FirstOrDefaultAsync();
    }

    public IQueryable<string> GetAllSecondaryCiks()
    {
        return GetAll().Where(cs => cs.SecondaryCiks.Count > 0).SelectMany(cs => cs.SecondaryCiks);
    }

    /// <summary>
    /// Returns the stock whose primary <c>Ticker</c> equals <paramref name="ticker"/>, or whose
    /// <c>SecondaryTickers</c> contains it. A single ticker symbol can legitimately appear on
    /// more than one company (e.g. a preferred-share ticker listed under both the parent REIT
    /// and its operating-partnership SEC filer); when that happens, a primary match is returned
    /// in preference to a secondary match so lookups remain deterministic.
    /// </summary>
    public async Task<EquityIssuer> GetUsByTicker(
        string ticker,
        CancellationToken cancellationToken = default
    )
    {
        var matches = GetCurrentUsListedCompanies()
            .Where(issuer =>
                issuer.Securities.Any(security =>
                    security.Listings.Any(listing =>
                        listing.MarketCountryCode == "US"
                        && listing.Active
                        && listing.Ticker == ticker
                        && (listing.IsDirectoryListed || listing.IsReferenceListed)
                    )
                )
            );
        var primary = await matches
            .Where(issuer =>
                issuer.Presentation.Listing.MarketCountryCode == "US"
                    ? issuer.Presentation.Listing.Ticker == ticker
                    : issuer.Presentation.PreviousListing.Ticker == ticker
            )
            .OrderBy(issuer => issuer.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
        if (primary.Count != 0)
            return primary.Count == 1 ? primary[0] : null;
        var owners = await matches
            .OrderBy(issuer => issuer.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
        return owners.Count == 1 ? owners[0] : null;
    }

    /// <summary>
    /// Returns the stock whose primary <c>Ticker</c> equals <paramref name="ticker"/>.
    /// Primary tickers are globally unique, so at most one row can match. Use this when the
    /// caller needs to enforce primary-ticker uniqueness rather than the more permissive
    /// primary-or-secondary lookup provided by <see cref="GetByTicker"/>.
    /// </summary>
    public async Task<EquityIssuer> GetPrimaryUsByTicker(string ticker)
    {
        var owners = GetCurrentUsMainLines()
            .Where(listing => listing.Ticker == ticker)
            .Select(listing => listing.Security.EquityIssuerId);
        return await GetAll().FirstOrDefaultAsync(issuer => owners.Contains(issuer.Id));
    }

    public IQueryable<EquityListing> GetCompletedPriceSeries() =>
        DbContext
            .Set<EquityListing>()
            .Where(listing => listing.MarketCountryCode == "US" && listing.PriceHistoryBackfilled);

    public virtual Task<Guid?> GetEquityListingId(Guid issuerId, string ticker) =>
        ResolveListingIdentity(issuerId, ticker, includeRecordedSymbols: false);

    public virtual Task<Guid?> GetRecordedEquityListingId(Guid issuerId, string ticker) =>
        ResolveListingIdentity(issuerId, ticker, includeRecordedSymbols: true);

    private async Task<Guid?> ResolveListingIdentity(
        Guid issuerId,
        string ticker,
        bool includeRecordedSymbols
    )
    {
        if (DbContext == null)
            return null;
        var ids = await DbContext
            .Set<EquityListing>()
            .Where(listing =>
                listing.Security.EquityIssuerId == issuerId
                && listing.MarketCountryCode == "US"
                && (
                    listing.Ticker == ticker
                    || includeRecordedSymbols
                        && listing.TickerAliases.Any(alias => alias.Ticker == ticker)
                )
            )
            .Select(listing => listing.Id)
            .OrderBy(id => id)
            .Take(2)
            .ToListAsync();
        return ids.Count == 1 ? ids[0] : null;
    }

    public IQueryable<EquityIssuer> GetByLegalEntityIdentifier(string lei) =>
        GetAll().Where(issuer => issuer.LegalEntityIdentifier == lei);

    // The issuers the SEC scrapers follow: EDGAR filers whose primary listing, if any, still trades.
    public IQueryable<EquityIssuer> GetFollowedSecFilers() =>
        GetAll()
            .Where(issuer =>
                issuer.Cik != null
                && (issuer.Presentation == null || issuer.Presentation.Listing.Active)
            );

    // EDGAR filers the SEC scrapers stopped following: their primary listing no longer trades.
    public IQueryable<EquityIssuer> GetDepartedSecFilers() =>
        GetAll()
            .Where(issuer =>
                issuer.Cik != null
                && issuer.Presentation != null
                && !UsEquityDirectory.MainLine(issuer).Active
            );

    public IQueryable<EquityIssuer> GetUsByTickers(IEnumerable<string> tickers)
    {
        var matchesTicker = MatchesUsTickers(tickers);
        if (DbContext == null || !DbContext.Database.IsRelational())
        {
            return GetCurrentUsListedCompanies()
                .Where(issuer =>
                    issuer.Securities.Any(security =>
                        security.Listings.AsQueryable().Any(matchesTicker)
                    )
                );
        }

        // Joining distinct matching issuer IDs from the listing table keeps PostgreSQL under
        // join_collapse_limit so IX_EquityListing_MarketCountryCode_Ticker drives the query.
        var matchingIssuerIds = GetListings()
            .Where(matchesTicker)
            .Select(listing => listing.Security.EquityIssuerId)
            .Distinct();

        return GetCurrentUsListedCompanies()
            .Join(
                matchingIssuerIds,
                issuer => issuer.Id,
                issuerId => issuerId,
                (issuer, _) => issuer
            );
    }

    private static Expression<Func<EquityListing, bool>> MatchesUsTickers(
        IEnumerable<string> tickers
    ) =>
        listing =>
            listing.MarketCountryCode == "US"
            && (listing.IsDirectoryListed || listing.IsReferenceListed)
            && tickers.Contains(listing.Ticker);

    /// <summary>The given companies among <see cref="GetCurrentUsListedCompanies"/>.</summary>
    public virtual IQueryable<EquityIssuer> GetCurrentUsDirectoryByIds(IEnumerable<Guid> ids)
    {
        return GetCurrentUsListedCompanies().Where(cs => ids.Contains(cs.Id));
    }

    /// <summary>
    /// Loads and locks one stock with FOR NO KEY UPDATE until the caller's current transaction
    /// completes. Writers that key data by an authoritative listed ticker use this immediately
    /// before saving, so company sync cannot change ticker ownership between validation and the
    /// write; competing stock writers stay serialized. The lock never blocks a plain foreign-key
    /// child insert (aggregate snapshots, securities, listings, prices), which only takes KEY
    /// SHARE on the issuer: a holdings aggregate rebuild holds that for minutes, and a FOR UPDATE
    /// load parked every identity writer behind it while it held the global identity lock. The
    /// holdings flush and the InstitutionalHolding insert trigger take NO KEY UPDATE on purpose,
    /// so that lane stays serialized with identity writers. No issuer writer deletes the row; an
    /// UPDATE of a unique key column escalates to the stronger lock on its own. An unchanged
    /// tracked snapshot is refreshed after the lock; pending changes are rejected rather than
    /// discarded.
    /// </summary>
    public Task<EquityIssuer> GetForUpdate(
        Guid commonStockId,
        CancellationToken cancellationToken = default
    ) => GetWithWriteLock(commonStockId, cancellationToken);

    private async Task<EquityIssuer> GetWithWriteLock(
        Guid commonStockId,
        CancellationToken cancellationToken
    )
    {
        if (!DbContext.Database.IsRelational())
        {
            return await GetAll()
                .FirstOrDefaultAsync(stock => stock.Id == commonStockId, cancellationToken);
        }

        var operation = nameof(GetForUpdate);
        if (DbContext.Database.CurrentTransaction == null)
            throw new InvalidOperationException($"{operation} requires an active transaction.");

        // A tracking raw-SQL query acquires the database lock but EF identity resolution returns
        // an already-tracked instance without refreshing its values. Callers commonly preload a
        // ticker snapshot before a provider fetch, so remember that state and reload only after
        // the write lock has serialized us with a concurrent designation writer.
        var trackedEntry = DbContext
            .ChangeTracker.Entries<EquityIssuer>()
            .FirstOrDefault(entry => entry.Entity.Id == commonStockId);
        if (trackedEntry != null && trackedEntry.State != EntityState.Unchanged)
        {
            throw new InvalidOperationException(
                $"{operation} cannot refresh CommonStock {commonStockId} while its tracked state "
                    + $"is {trackedEntry.State}; save, discard, or detach pending changes first."
            );
        }

        var pendingGraphEntry = DbContext
            .ChangeTracker.Entries()
            .FirstOrDefault(entry =>
                entry.State != EntityState.Unchanged
                && (
                    entry.Entity is EquitySecurity security
                        && security.EquityIssuerId == commonStockId
                    || entry.Entity is EquityListing listing
                        && listing.Security?.EquityIssuerId == commonStockId
                    || entry.Entity is EquityIssuerPresentation presentation
                        && presentation.EquityIssuerId == commonStockId
                )
            );
        if (pendingGraphEntry != null)
            throw new InvalidOperationException(
                $"{operation} cannot refresh a directory graph with pending {pendingGraphEntry.State} changes."
            );

        FormattableString query =
            $"""SELECT * FROM "EquityIssuer" WHERE "Id" = {commonStockId} FOR NO KEY UPDATE""";
        EquityIssuer stock = await GetDbSet()
            .FromSqlInterpolated(query)
            .Include(issuer => issuer.Presentation)
                .ThenInclude(presentation => presentation.Listing)
                    .ThenInclude(listing => listing.Security)
            .Include(issuer => issuer.Securities)
                .ThenInclude(security => security.Listings)
            .SingleOrDefaultAsync(cancellationToken);
        if (stock != null && trackedEntry != null)
        {
            await DbContext.Entry(stock).ReloadAsync(cancellationToken);
            var graph = stock
                .Securities.SelectMany(security =>
                    new object[] { security }.Concat(security.Listings)
                )
                .ToList();
            if (stock.Presentation != null)
                graph.Add(stock.Presentation);
            foreach (var entity in graph)
            {
                var entry = DbContext.Entry(entity);
                if (entry.State != EntityState.Unchanged)
                    throw new InvalidOperationException(
                        $"{operation} cannot refresh a directory graph with pending changes."
                    );
                await entry.ReloadAsync(cancellationToken);
            }
        }

        return stock;
    }

    public IQueryable<string> GetUsPrimaryTickers() =>
        GetCurrentUsMainLines().Select(listing => listing.Ticker);

    public IQueryable<string> GetUsSecondaryTickers() =>
        GetCurrentUsListedCompanies()
            .SelectMany(issuer => issuer.Securities)
            .SelectMany(security => security.Listings)
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && listing.IsDirectoryListed
                && !UsEquityDirectory.IsMainUsLine(listing)
            )
            .Select(listing => listing.Ticker);

    /// <summary>
    /// Retired CUSIPs recorded when a stock's CUSIP changed. They belong to the
    /// CommonStock aggregate (no independent lifecycle), so access lives here
    /// rather than in a dedicated repository.
    /// </summary>
    public IQueryable<EquityIssuerCusipAlias> GetCusipAliases()
    {
        return DbContext.Set<EquityIssuerCusipAlias>().AsQueryable();
    }

    public EquityIssuerCusipAlias AddCusipAlias(EquityIssuerCusipAlias alias)
    {
        DbContext.Set<EquityIssuerCusipAlias>().Add(alias);
        return alias;
    }

    public void DeleteCusipAlias(EquityIssuerCusipAlias alias)
    {
        DbContext.Set<EquityIssuerCusipAlias>().Remove(alias);
    }

    /// <summary>The watched numbers an identity write must keep in step with the aliases it changes.</summary>
    public IQueryable<LateCusipSeries> GetLateCusipSeries() => DbContext.Set<LateCusipSeries>();

    public void AddLateCusipSeries(LateCusipSeries series) =>
        DbContext.Set<LateCusipSeries>().Add(series);

    // The merge must check proof after rekeying. The SEC module owns both tables and stores
    // verdicts and proof kinds by name.
    public IQueryable<string> GetDocumentedHandovers(Guid issuerId) =>
        DbContext.Database.SqlQuery<string>(
            $"""
            SELECT "Cusip" AS "Value" FROM "CusipHandoverVerdict"
            WHERE "EquityIssuerId" = {issuerId}
              AND "Verdict" = {nameof(CusipHandoverOutcome.Proven)}
              AND "WithdrawalProof" IS NULL AND "ProofKind" <> {nameof(
                CusipHandoverProof.SameNumber
            )}
            """
        );

    /// <summary>Discards decisions inside the identity transaction that invalidated their proof.</summary>
    public Task<int> DiscardLateCusipQuarters(
        Guid[] seriesIds,
        CancellationToken cancellationToken = default
    ) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM \"LateCusipQuarter\" WHERE \"SeriesId\" = ANY({seriesIds})",
            cancellationToken
        );

    /// <summary>
    /// The first and last settlement days on which the SEC fails archive states each CUSIP, under any
    /// symbol. A CUSIP it never states has no entry.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, CusipSettlementDates>> GetCusipSettlementDates(
        IReadOnlyCollection<string> cusips,
        CancellationToken cancellationToken = default
    )
    {
        // Another module owns the archive's table, so it is read by name where the context maps it.
        if (
            cusips.Count == 0
            || DbContext == null
            || !DbContext.Database.IsRelational()
            || !DbContext
                .Model.GetEntityTypes()
                .Any(entity => entity.GetTableName() == "FailToDeliverCusipSpan")
        )
            return new Dictionary<string, CusipSettlementDates>();
        var numbers = cusips.Select(cusip => cusip.ToUpperInvariant()).Distinct().ToArray();
        return await DbContext
            .Database.SqlQuery<CusipSettlementDates>(
                $"""
                SELECT "Cusip", min("FirstSettledOn") AS "FirstSettledOn", max("LastSettledOn") AS "LastSettledOn"
                FROM "FailToDeliverCusipSpan" WHERE "Cusip" = ANY({numbers}) GROUP BY "Cusip"
                """
            )
            .ToDictionaryAsync(
                row => row.Cusip,
                StringComparer.OrdinalIgnoreCase,
                cancellationToken
            );
    }

    public IQueryable<EquityIssuerSuccession> GetSuccessions() =>
        DbContext.Set<EquityIssuerSuccession>().AsQueryable();

    public void AddSuccession(EquityIssuerSuccession succession) =>
        DbContext.Set<EquityIssuerSuccession>().Add(succession);

    /// <summary>
    /// The day each issuer's latest successor registrant took its ticker over; evidence settled
    /// before it describes a predecessor's share.
    /// </summary>
    public async Task<Dictionary<Guid, DateOnly>> GetHandovers(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    ) =>
        await GetSuccessions()
            .Where(succession => issuerIds.Contains(succession.EquityIssuerId))
            .GroupBy(succession => succession.EquityIssuerId)
            .Select(group => new
            {
                group.Key,
                HandoverOn = group.Max(succession => succession.HandoverOn),
            })
            .ToDictionaryAsync(row => row.Key, row => row.HandoverOn, cancellationToken);

    /// <summary>
    /// CUSIPs of a filer's OTHER listed securities (sibling share classes, units),
    /// keyed to the exact secondary ticker they identify. Same aggregate reasoning
    /// as the CUSIP aliases: no independent lifecycle, so access lives here.
    /// </summary>
    public IQueryable<EquityListingCusipEvidence> GetListedCusips()
    {
        return DbContext.Set<EquityListingCusipEvidence>().AsQueryable();
    }

    public EquityListingCusipEvidence AddListedCusip(EquityListingCusipEvidence listedCusip)
    {
        DbContext.Set<EquityListingCusipEvidence>().Add(listedCusip);
        return listedCusip;
    }

    public void DeleteListedCusip(EquityListingCusipEvidence listedCusip)
    {
        DbContext.Set<EquityListingCusipEvidence>().Remove(listedCusip);
    }

    public virtual IQueryable<EquityListingRetirementEvidence> GetDelistedListings()
    {
        return DbContext.Set<EquityListingRetirementEvidence>().AsQueryable();
    }

    public EquityListingRetirementEvidence AddDelistedListing(
        EquityListingRetirementEvidence delistedListing
    )
    {
        DbContext.Set<EquityListingRetirementEvidence>().Add(delistedListing);
        return delistedListing;
    }

    public void DeleteDelistedListing(EquityListingRetirementEvidence delistedListing)
    {
        DbContext.Set<EquityListingRetirementEvidence>().Remove(delistedListing);
    }

    public async Task<EquityListingRetirementEvidence> GetDelistedListingForUpdate(
        Guid delistedListingId,
        CancellationToken cancellationToken = default
    )
    {
        var listings = DbContext.Set<EquityListingRetirementEvidence>();
        if (!DbContext.Database.IsRelational())
        {
            return await listings.FirstOrDefaultAsync(
                listing => listing.Id == delistedListingId,
                cancellationToken
            );
        }

        if (DbContext.Database.CurrentTransaction == null)
            throw new InvalidOperationException(
                "GetDelistedListingForUpdate requires an active transaction."
            );

        var trackedEntry = DbContext
            .ChangeTracker.Entries<EquityListingRetirementEvidence>()
            .FirstOrDefault(entry => entry.Entity.Id == delistedListingId);
        if (trackedEntry != null && trackedEntry.State != EntityState.Unchanged)
        {
            throw new InvalidOperationException(
                $"GetDelistedListingForUpdate cannot refresh listing {delistedListingId} while "
                    + $"its tracked state is {trackedEntry.State}."
            );
        }

        var listing = await listings
            .FromSqlInterpolated(
                $"""SELECT * FROM "EquityListingRetirementEvidence" WHERE "Id" = {delistedListingId} FOR UPDATE"""
            )
            .FirstOrDefaultAsync(cancellationToken);
        if (listing != null && trackedEntry != null)
            await DbContext.Entry(listing).ReloadAsync(cancellationToken);

        return listing;
    }

    /// <summary>
    /// Retired primary tickers recorded when the SEC sync renamed a stock's symbol.
    /// Same aggregate reasoning as the CUSIP aliases: no independent lifecycle, so
    /// access lives here rather than in a dedicated repository. Consulted only on
    /// the miss path — a live ticker always resolves before any alias is looked at.
    /// </summary>
    public IQueryable<EquityIssuerTickerAlias> GetTickerAliases()
    {
        return DbContext.Set<EquityIssuerTickerAlias>().AsQueryable();
    }

    /// <summary>
    /// The trading symbols each issuer stated on its filings' cover pages, one row per symbol and
    /// filing. A filing around a ticker change can state the old and the new symbol of one security,
    /// so two symbols on one filing are not proof of two securities.
    /// </summary>
    public IQueryable<EquityIssuerTickerEvidence> GetTickerEvidence()
    {
        return DbContext.Set<EquityIssuerTickerEvidence>().AsQueryable();
    }

    public EquityIssuerTickerAlias AddTickerAlias(EquityIssuerTickerAlias alias)
    {
        DbContext.Set<EquityIssuerTickerAlias>().Add(alias);
        return alias;
    }

    public void DeleteTickerAlias(EquityIssuerTickerAlias alias)
    {
        DbContext.Set<EquityIssuerTickerAlias>().Remove(alias);
    }
}
