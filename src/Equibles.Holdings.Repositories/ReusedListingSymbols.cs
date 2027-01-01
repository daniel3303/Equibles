using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Identity;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.Repositories.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

/// <summary>
/// The US symbols more than one security of an issuer has held, and the evidence that names the
/// security behind a position filed under one: the filed CUSIP first, then the recorded listing
/// dates. A position neither settles belongs to no security: it is never given to the one trading
/// today, and callers leave it out of every security's figures.
/// </summary>
public class ReusedListingSymbols
{
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    private readonly Dictionary<(Guid EquityIssuerId, string Ticker), List<Holder>> _symbols;
    private readonly HashSet<(Guid EquityIssuerId, string Cusip)> _unplacedCusips;

    private ReusedListingSymbols(
        Dictionary<(Guid, string), List<Holder>> symbols,
        HashSet<(Guid, string)> unplacedCusips
    )
    {
        _symbols = symbols;
        _unplacedCusips = unplacedCusips;
    }

    public IReadOnlyCollection<(Guid EquityIssuerId, string Ticker)> Symbols => _symbols.Keys;

    /// <summary>
    /// The US symbols more than one security of an issuer has used, one of them a line of the
    /// issuer's own and no exchange-traded product. Two notes that followed each other under one
    /// symbol are left out: they say nothing about their bank's shares.
    /// </summary>
    internal static async Task<List<(Guid EquityIssuerId, string Ticker)>> LoadCompanySymbols(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var reused = await dbContext
            .Set<EquityListing>()
            .Where(listing => listing.MarketCountryCode == "US")
            .GroupBy(listing => new { listing.Security.EquityIssuerId, listing.Ticker })
            .Where(symbol =>
                symbol.Select(listing => listing.EquitySecurityId).Distinct().Count() > 1
            )
            .Select(symbol => symbol.Key)
            .ToListAsync(cancellationToken);
        if (reused.Count == 0)
            return [];

        var issuerIds = reused.Select(symbol => symbol.EquityIssuerId).Distinct().ToList();
        var products = await UsedSymbols(dbContext.ProductListings());
        var used = await UsedSymbols(
            dbContext.Set<EquityListing>().Where(listing => listing.MarketCountryCode == "US")
        );
        var companySymbols = used.Except(products)
            .Select(use => (use.EquityIssuerId, use.Ticker))
            .ToHashSet();
        return reused
            .Select(symbol => (symbol.EquityIssuerId, symbol.Ticker))
            .Where(companySymbols.Contains)
            .ToList();

        async Task<
            HashSet<(Guid EquityIssuerId, string Ticker, Guid EquitySecurityId)>
        > UsedSymbols(IQueryable<EquityListing> listings) => (
                await listings
                    .Where(listing => issuerIds.Contains(listing.Security.EquityIssuerId))
                    .Select(listing => new
                    {
                        listing.Security.EquityIssuerId,
                        listing.Ticker,
                        listing.EquitySecurityId,
                    })
                    .ToListAsync(cancellationToken)
            ).Select(use => (use.EquityIssuerId, use.Ticker, use.EquitySecurityId)).ToHashSet();
    }

    public static async Task<ReusedListingSymbols> Load(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Count == 0)
            return new ReusedListingSymbols([], []);

        var ids = issuerIds.ToArray();
        var symbols = (
            await (
                from listing in dbContext.Set<EquityListing>()
                join security in dbContext.Set<EquitySecurity>()
                    on listing.EquitySecurityId equals security.Id
                where
                    listing.MarketCountryCode == "US"
                    && EF.Parameter(ids).Contains(security.EquityIssuerId)
                select new
                {
                    listing.Id,
                    listing.Ticker,
                    listing.Active,
                    listing.ListedOn,
                    listing.DelistedOn,
                    IsPresented = UsEquityDirectory.IsMainUsLine(listing),
                    listing.EquitySecurityId,
                    security.EquityIssuerId,
                    security.Cusip,
                    security.Isin,
                }
            ).ToListAsync(cancellationToken)
        ).GroupBy(listing => (listing.EquityIssuerId, listing.Ticker)).Where(symbol => symbol.Select(listing => listing.EquitySecurityId).Distinct().Skip(1).Any()).ToList();
        if (symbols.Count == 0)
            return new ReusedListingSymbols([], []);

        var reusedIssuerIds = symbols.Select(symbol => symbol.Key.EquityIssuerId).ToHashSet();
        var aliases = await dbContext
            .Set<EquityIssuerCusipAlias>()
            .Where(alias => reusedIssuerIds.Contains(alias.EquityIssuerId))
            .Select(alias => new
            {
                alias.EquityIssuerId,
                alias.EquitySecurityId,
                alias.Cusip,
            })
            .ToListAsync(cancellationToken);
        var aliasesBySecurity = aliases.ToLookup(alias => alias.EquitySecurityId);
        var listingIds = symbols
            .SelectMany(symbol => symbol)
            .Select(listing => listing.Id)
            .ToList();
        var starts = (
            await dbContext
                .Set<EquityListingSymbolStart>()
                .Where(start => listingIds.Contains(start.EquityListingId))
                .Select(start => new
                {
                    start.EquityListingId,
                    start.Ticker,
                    start.StartsOn,
                })
                .ToListAsync(cancellationToken)
        ).ToDictionary(
            start => (start.EquityListingId, start.Ticker),
            start => (DateOnly?)start.StartsOn
        );

        return new ReusedListingSymbols(
            symbols.ToDictionary(
                symbol => symbol.Key,
                symbol =>
                    symbol
                        .GroupBy(listing => listing.EquitySecurityId)
                        .Select(security =>
                        {
                            var trades = security.Any(listing =>
                                listing.Active && listing.DelistedOn == null
                            );
                            return new Holder(
                                security.Key,
                                security.Select(listing => listing.Id).ToHashSet(),
                                security
                                    .SelectMany(listing =>
                                        new[]
                                        {
                                            listing.Cusip,
                                            InternationalSecurityIdentifiers.EmbeddedCusip(
                                                listing.Isin
                                            ),
                                        }
                                    )
                                    .Concat(
                                        aliasesBySecurity[security.Key].Select(alias => alias.Cusip)
                                    )
                                    .Where(cusip => !string.IsNullOrWhiteSpace(cusip))
                                    .ToHashSet(IgnoreCase),
                                IsPresented: security.Any(listing => listing.IsPresented),
                                Trades: trades,
                                ListedOn: security.All(listing => listing.ListedOn != null)
                                    ? security.Min(listing => listing.ListedOn)
                                    : null,
                                SymbolStartsOn: security.Min(listing =>
                                    starts.GetValueOrDefault((listing.Id, listing.Ticker))
                                ),
                                EndedOn: !trades
                                && security.All(listing => listing.DelistedOn != null)
                                    ? security.Max(listing => listing.DelistedOn)
                                    : null
                            );
                        })
                        .ToList()
            ),
            aliases
                .Where(alias => alias.EquitySecurityId == null)
                .Select(alias => (alias.EquityIssuerId, alias.Cusip.ToUpperInvariant()))
                .ToHashSet()
        );
    }

    public bool Contains(Guid issuerId, string ticker) => _symbols.ContainsKey((issuerId, ticker));

    public IEnumerable<Guid> SecurityIds(Guid issuerId, string ticker) =>
        _symbols[(issuerId, ticker)].Select(holder => holder.SecurityId);

    /// <summary>
    /// The security a position under a reused symbol is in, or null when the evidence does not
    /// settle it. A CUSIP one of them alone is recorded with wins over the dates, since a late
    /// filer keeps stating a retired one. Otherwise the dates name the security, unless it is
    /// recorded with other CUSIPs than the filed one.
    /// </summary>
    public Guid? SecurityOf(Guid issuerId, string ticker, string cusip, DateOnly reportDate)
    {
        var holders = _symbols[(issuerId, ticker)];
        var filed = string.IsNullOrWhiteSpace(cusip) ? null : cusip.Trim().ToUpperInvariant();
        var named = holders.Where(holder => filed != null && holder.Cusips.Contains(filed));
        if (named.Take(2).ToList() is [var only])
            return only.SecurityId;

        var trading = HolderOn(holders, reportDate);
        var contradicted =
            trading != null
            && filed != null
            && trading.Cusips.Count > 0
            && !trading.Cusips.Contains(filed)
            && !_unplacedCusips.Contains((issuerId, filed));
        return contradicted ? null : trading?.SecurityId;
    }

    /// <summary>
    /// The splits that changed the share count of a position under <paramref name="ticker"/>.
    /// Under a reused symbol only the splits of the position's own security count: a split that
    /// states another's listing is left out, and one that states no listing counts when the dates
    /// name the security that traded under the symbol that day. None for an unsettled position.
    /// </summary>
    public List<StockSplit> ShareCountSplits(
        IReadOnlyList<StockSplit> splits,
        Guid issuerId,
        string primaryTicker,
        string ticker,
        Guid? securityId
    )
    {
        if (!_symbols.TryGetValue((issuerId, ticker), out var holders))
            return ShareCountSplitScope.ForListedSeries(splits, primaryTicker, ticker);
        if (securityId == null)
            return [];

        var own = holders.Single(holder => holder.SecurityId == securityId);
        var others = holders
            .Where(holder => holder != own)
            .SelectMany(holder => holder.ListingIds)
            .ToHashSet();
        return ShareCountSplitScope.ForListedSeries(
            splits.Where(split =>
                split.EquityListingId is { } listingId
                    ? !others.Contains(listingId)
                    : !IgnoreCase.Equals(split.PriceSeriesTicker, ticker)
                        || HolderOn(holders, split.EffectiveDate) == own
            ),
            own.IsPresented ? primaryTicker : null,
            ticker
        );
    }

    // The one security whose dates allow the day, when every other's rule it out. Two securities
    // of an issuer never trade under one symbol at once, so a recorded end also dates the start of
    // whichever traded after it, and a recorded start the end of whichever traded before it. One
    // with no end recorded or implied may have ended before the day, so it is never the answer.
    private static Holder HolderOn(List<Holder> holders, DateOnly date)
    {
        var possible = holders
            .Where(holder => !(StartOf(holder, holders) > date) && !(EndOf(holder, holders) < date))
            .Take(2)
            .ToList();
        return possible is [var only] && (only.Trades || EndOf(only, holders) != null)
            ? only
            : null;
    }

    // The symbol start is no start here: it dates the symbol, and a security renamed to it keeps
    // its earlier positions, which are filed under today's symbol too.
    private static DateOnly? StartOf(Holder holder, List<Holder> holders) =>
        holder.ListedOn
        ?? holders
            .Where(other =>
                other != holder
                && other.EndedOn != null
                && (holder.Trades || holder.EndedOn > other.EndedOn)
            )
            .Max(other => other.EndedOn)
            ?.AddDays(1);

    private static DateOnly? EndOf(Holder holder, List<Holder> holders) =>
        holder.Trades
            ? null
            : holder.EndedOn
                ?? holders
                    .Where(other => other != holder && other.Trades)
                    .Min(other => other.SymbolStartsOn ?? other.ListedOn)
                    ?.AddDays(-1);

    private record Holder(
        Guid SecurityId,
        HashSet<Guid> ListingIds,
        HashSet<string> Cusips,
        bool IsPresented,
        bool Trades,
        DateOnly? ListedOn,
        DateOnly? SymbolStartsOn,
        DateOnly? EndedOn
    );
}
