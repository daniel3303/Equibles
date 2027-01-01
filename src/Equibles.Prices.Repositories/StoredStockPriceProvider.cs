using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Prices.Repositories;

public class StoredStockPriceProvider : IStockPriceProvider
{
    private const int LookbackDays = 7;

    private readonly EquiblesFinancialDbContext _dbContext;

    public StoredStockPriceProvider(EquiblesFinancialDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<
        Dictionary<(Guid CommonStockId, string ListedTicker, DateOnly Date), decimal>
    > GetClosingPrices(
        IEnumerable<(Guid CommonStockId, string ListedTicker, DateOnly Date)> requests,
        CancellationToken cancellationToken = default
    )
    {
        var result = new Dictionary<(Guid, string, DateOnly), decimal>();
        var requestList = requests.ToList();
        if (requestList.Count == 0)
            return result;

        // Hoist US listing metadata once across every requested date so per-date reads stay
        // join-free. Listing.Ticker is intentionally not prefiltered because a renamed secondary
        // listing can still hold historical bars under its older SourceTicker.
        var allStockIds = requestList.Select(r => r.CommonStockId).Distinct().ToList();
        var listingMetadata = await _dbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && allStockIds.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new
            {
                listing.Id,
                CommonStockId = listing.Security.EquityIssuerId,
                IsMainUsLine = UsEquityDirectory.IsMainUsLine(listing),
                PrimaryTicker = UsEquityDirectory.MainLine(listing.Security.Issuer).Ticker,
                HasDuplicateUsTicker = _dbContext
                    .Set<EquityListing>()
                    .Any(other =>
                        other.Id != listing.Id
                        && other.MarketCountryCode == "US"
                        && other.Ticker == listing.Ticker
                        && other.Security.EquityIssuerId == listing.Security.EquityIssuerId
                    ),
            })
            .ToListAsync(cancellationToken);

        var eligibleListings = listingMetadata
            .Where(listing => listing.IsMainUsLine || !listing.HasDuplicateUsTicker)
            .ToList();
        if (eligibleListings.Count == 0)
            return result;

        var eligibleByListingId = eligibleListings.ToDictionary(listing => listing.Id);
        var eligibleByStockId = eligibleListings
            .GroupBy(listing => listing.CommonStockId)
            .ToDictionary(group => group.Key, group => group.ToList());

        // Group by date so we can batch-query per reporting period
        var byDate = requestList
            .GroupBy(r => r.Date)
            .ToDictionary(
                g => g.Key,
                g => g.Select(r => (r.CommonStockId, r.ListedTicker)).Distinct().ToList()
            );

        foreach (var (date, listings) in byDate)
        {
            var minDate = date.AddDays(-LookbackDays);
            var stockIds = listings.Select(l => l.CommonStockId).Distinct().ToList();
            // The stored series ticker is normalized uppercase; fold the request the same way
            // so one non-canonical spelling can't silently park a class's positions pending.
            var secondaryTickers = listings
                .Where(l => l.ListedTicker != null)
                .Select(l => l.ListedTicker.ToUpperInvariant())
                .ToHashSet(StringComparer.Ordinal);

            var eligibleListingIds = new List<Guid>();
            foreach (var stockId in stockIds)
            {
                if (!eligibleByStockId.TryGetValue(stockId, out var stockListings))
                    continue;

                foreach (var stockListing in stockListings)
                {
                    if (stockListing.IsMainUsLine || secondaryTickers.Count > 0)
                        eligibleListingIds.Add(stockListing.Id);
                }
            }

            if (eligibleListingIds.Count == 0)
                continue;

            // Query EquityDailyStockPrice directly by EquityListingId without joins so Postgres
            // answers each window strictly from IX_EquityDailyStockPrice_ListingSeries.
            var rawPrices = await _dbContext
                .Set<EquityDailyStockPrice>()
                .AsNoTracking()
                .Where(p =>
                    eligibleListingIds.Contains(p.EquityListingId)
                    && p.Date >= minDate
                    && p.Date <= date
                    && p.Volume > 0
                )
                .Select(p => new
                {
                    p.EquityListingId,
                    p.SourceTicker,
                    p.Date,
                    p.Close,
                })
                .ToListAsync(cancellationToken);

            var prices = rawPrices
                .Select(p => (Price: p, Meta: eligibleByListingId[p.EquityListingId]))
                .Where(row =>
                    row.Meta.IsMainUsLine
                    || (
                        row.Price.SourceTicker != null
                        && secondaryTickers.Contains(row.Price.SourceTicker)
                    )
                )
                .Select(row => new
                {
                    row.Meta.CommonStockId,
                    ListedTicker = row.Price.SourceTicker,
                    row.Meta.PrimaryTicker,
                    row.Price.Date,
                    row.Price.Close,
                });

            // Pick the latest price per exact series
            var latestBySeries = prices.LatestPerGroup(
                p => (p.CommonStockId, p.ListedTicker),
                p => p.Date
            );
            var byRequestedListing = latestBySeries.ToDictionary(p =>
                (
                    p.CommonStockId,
                    // The caller addresses the primary series as null; a secondary by its
                    // symbol, folded uppercase to match the request normalization above.
                    ListedTicker: string.Equals(
                        p.ListedTicker,
                        p.PrimaryTicker,
                        StringComparison.OrdinalIgnoreCase
                    )
                        ? null
                        : p.ListedTicker.ToUpperInvariant()
                )
            );

            foreach (var listing in listings)
            {
                var lookup = (listing.CommonStockId, listing.ListedTicker?.ToUpperInvariant());
                if (byRequestedListing.TryGetValue(lookup, out var price))
                {
                    result[(listing.CommonStockId, listing.ListedTicker, date)] = price.Close;
                }
            }
        }

        return result;
    }
}
