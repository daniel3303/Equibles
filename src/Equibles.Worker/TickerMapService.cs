using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Worker;

[Service]
public class TickerMapService
{
    private readonly IServiceScopeFactory _scopeFactory;

    public TickerMapService(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    /// <summary>
    /// Maps stored primary tickers to stock ids. The default comparer is case-insensitive for
    /// sources that vary letter case of the SAME security's symbol. Sources whose casing is
    /// itself identity — FINRA writes preferred/when-issued suffixes in lowercase (TpC is a
    /// DIFFERENT security from TPC) — must pass <see cref="StringComparer.Ordinal"/>, or the
    /// case-fold silently merges two securities onto one stock.
    /// </summary>
    public async Task<Dictionary<string, Guid>> Build(
        List<string> tickersToSync,
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var query =
            tickersToSync?.Count > 0
                ? stockRepo.GetUsByTickers(tickersToSync)
                : stockRepo.GetCurrentUsDirectory();
        var delistedListings = stockRepo.GetDelistedListings();
        query = query.Where(stock =>
            !delistedListings.Any(listing =>
                listing.EquityIssuerId == stock.Id
                && listing.ListedTicker == stock.Presentation.Listing.Ticker
            )
        );

        var rows = await query
            .Select(s => new { Ticker = s.Presentation.Listing.Ticker, s.Id })
            .ToListAsync(cancellationToken);
        // Two active issuers claiming one ticker fail closed, as in BuildListed: materialising
        // straight into a dictionary threw on the duplicate key and halted every lane that maps.
        return rows.GroupBy(row => row.Ticker, comparer ?? StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(row => row.Id).Distinct().Count() == 1)
            .ToDictionary(
                group => group.Key,
                group => group.First().Id,
                comparer ?? StringComparer.OrdinalIgnoreCase
            );
    }

    /// <summary>
    /// Maps every current primary or authoritative exchange-traded reference ticker to its exact
    /// listing identity. Duplicate ticker claims fail closed instead of selecting an arbitrary filer.
    /// </summary>
    public async Task<Dictionary<string, ListedSecurityKey>> BuildListed(
        List<string> tickersToSync,
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var stocks = await stockRepo
            .GetCurrentUsDirectory()
            .Where(stock => stock.Presentation.Listing.Active)
            .Select(stock => new
            {
                stock.Id,
                Ticker = stock.Presentation.Listing.Ticker,
                ReferenceTickers = stock
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US" && (nativeListing.IsReferenceListed)
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList(),
            })
            .ToListAsync(cancellationToken);
        var rawDelisted = await stockRepo
            .GetDelistedListings()
            .Select(listing => new ListedSecurityKey(listing.EquityIssuerId, listing.ListedTicker))
            .ToListAsync(cancellationToken);
        var primaryByStock = stocks.ToDictionary(stock => stock.Id, stock => stock.Ticker);
        var delistedSet = rawDelisted
            .Select(listing =>
            {
                var primary = primaryByStock.GetValueOrDefault(listing.CommonStockId);
                var canonical =
                    primary != null
                    && string.Equals(
                        TickerNormalizer.NormalizeDashListed(listing.ListedTicker),
                        TickerNormalizer.NormalizeDashListed(primary),
                        StringComparison.OrdinalIgnoreCase
                    )
                        ? primary
                        : listing.ListedTicker;
                return new ListedSecurityKey(listing.CommonStockId, canonical);
            })
            .ToHashSet();
        var requested =
            tickersToSync?.Count > 0
                ? tickersToSync.ToHashSet(comparer ?? StringComparer.OrdinalIgnoreCase)
                : null;
        var claims = stocks
            .SelectMany(stock =>
                new[] { stock.Ticker }
                    .Concat(stock.ReferenceTickers ?? [])
                    .Where(ticker => !string.IsNullOrWhiteSpace(ticker))
                    .Distinct(comparer ?? StringComparer.OrdinalIgnoreCase)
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
            .Where(claim => requested == null || requested.Contains(claim.Key))
            .Where(claim => !delistedSet.Contains(claim.Value))
            .GroupBy(claim => claim.Key, comparer ?? StringComparer.OrdinalIgnoreCase)
            .Where(group =>
                group.Select(claim => claim.Value.CommonStockId).Distinct().Count() == 1
            )
            .Select(group => group.First());

        return claims.ToDictionary(
            claim => claim.Key,
            claim => claim.Value,
            comparer ?? StringComparer.OrdinalIgnoreCase
        );
    }

    public async Task<Dictionary<string, EquityListingReference>> BuildNativeListed(
        List<string> tickersToSync,
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        var source = await BuildListed(tickersToSync, cancellationToken, comparer);
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var issuerIds = source.Values.Select(row => row.CommonStockId).Distinct().ToList();
        var candidates = await repository
            .GetAll()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new EquityListingReference(
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Ticker
            ))
            .ToListAsync(cancellationToken);
        var mappings = candidates
            .GroupBy(listing => new ListedSecurityKey(listing.EquityIssuerId, listing.ListedTicker))
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());
        return source.ToDictionary(
            row => row.Key,
            row =>
                mappings.TryGetValue(row.Value, out var listing)
                    ? listing
                    : throw new InvalidOperationException(
                        $"No native identity for {row.Value.CommonStockId}/{row.Value.ListedTicker}."
                    ),
            comparer ?? StringComparer.OrdinalIgnoreCase
        );
    }

    /// <summary>
    /// Every current US primary, reference and secondary line with no ticker filter, and the
    /// secondary lines among them: each symbol's holder today, whatever subset an import syncs.
    /// </summary>
    public async Task<(
        Dictionary<string, EquityListingReference> Lines,
        Dictionary<string, EquityListingReference> Secondary
    )> BuildUnfilteredNativeListed(
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        var lines = await BuildNativeListed([], cancellationToken, comparer);
        var secondary = await BuildSecondaryNativeListed(
            lines.Keys,
            [],
            cancellationToken,
            comparer
        );
        foreach (var (ticker, listing) in secondary)
            lines.TryAdd(ticker, listing);
        return (lines, secondary);
    }

    /// <summary>
    /// The recorded first dates each symbol names its listing; a map built from today's tickers
    /// admits a listing on an earlier date only through <see cref="ListingSymbolStarts.Admitted"/>.
    /// </summary>
    public async Task<ListingSymbolStarts> LoadSymbolStarts(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        return new ListingSymbolStarts(
            await repository.GetSymbolStarts().AsNoTracking().ToListAsync(cancellationToken)
        );
    }

    /// <summary>
    /// The recorded spans each former symbol named its listing; a map built from today's tickers
    /// files a former symbol's rows only through the <see cref="ListingFormerSymbols"/> overlay.
    /// </summary>
    public async Task<ListingFormerSymbols> LoadFormerSymbols(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        return new ListingFormerSymbols(
            await repository.GetFormerSymbols().AsNoTracking().ToListAsync(cancellationToken)
        );
    }

    /// <summary>
    /// The foreign companies' US over-the-counter lines that may claim a FINRA symbol, per
    /// <see cref="OverTheCounterListingClaims"/>; no map this service builds holds them.
    /// </summary>
    public async Task<OverTheCounterListingClaims> LoadOverTheCounterClaims(
        List<string> tickersToSync,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        return await OverTheCounterListingClaims.Build(
            scope.ServiceProvider.GetRequiredService<EquityListingRepository>(),
            tickersToSync,
            cancellationToken
        );
    }

    /// <summary>
    /// The other directory-listed US lines of current filers, per
    /// <see cref="SecondaryListingClaims"/>; <paramref name="claimedTickers"/> are the keys the
    /// caller's map already holds.
    /// </summary>
    public async Task<Dictionary<string, EquityListingReference>> BuildSecondaryNativeListed(
        ICollection<string> claimedTickers,
        List<string> tickersToSync,
        CancellationToken cancellationToken,
        StringComparer comparer = null
    )
    {
        using var scope = _scopeFactory.CreateScope();
        return await SecondaryListingClaims.Build(
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>(),
            scope.ServiceProvider.GetRequiredService<EquityListingRepository>(),
            claimedTickers,
            tickersToSync,
            comparer ?? StringComparer.OrdinalIgnoreCase,
            cancellationToken
        );
    }
}
