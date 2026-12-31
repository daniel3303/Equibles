using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

// Restates market activity one exact listed price series at a time. A company's row deliberately
// combines sibling share classes for ranking, but a split attributed to one class must never
// multiply the others, and an exchange-traded product's row takes only its own listing's splits.
// The persisted listing breakdown keeps this read path bounded.
[Service]
public class MarketActivityShareRestater
{
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly StockSplitRepository _stockSplitRepository;

    public MarketActivityShareRestater(
        EquityIssuerRepository commonStockRepository,
        StockSplitRepository stockSplitRepository
    )
    {
        _commonStockRepository = commonStockRepository;
        _stockSplitRepository = stockSplitRepository;
    }

    public async Task RestateMarketActivity(
        IReadOnlyList<MarketWideStockActivity> activity,
        DateOnly currentReportDate,
        DateOnly previousReportDate,
        CancellationToken cancellationToken = default
    )
    {
        var stockIds = activity.Select(row => row.CommonStockId).Distinct().ToArray();
        if (stockIds.Length == 0)
            return;

        var primaryTickers = await _commonStockRepository
            .GetCurrentUsDirectoryByIds(stockIds)
            .AsNoTracking()
            .Select(stock => new { stock.Id, Ticker = UsEquityDirectory.MainLine(stock).Ticker })
            .ToDictionaryAsync(stock => stock.Id, stock => stock.Ticker, cancellationToken);
        var splitsByStock = (
            await _stockSplitRepository
                .GetEffective(DateOnly.FromDateTime(DateTime.UtcNow))
                .AsNoTracking()
                .Where(split => stockIds.Contains(split.EquityIssuerId))
                .ToListAsync(cancellationToken)
        )
            .GroupBy(split => split.EquityIssuerId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<StockSplit>)group.ToList());

        var productTickers = await LoadProductTickers(
            activity.Where(row => splitsByStock.ContainsKey(row.CommonStockId)),
            cancellationToken
        );

        var earlierReportDate =
            previousReportDate < currentReportDate ? previousReportDate : currentReportDate;
        foreach (var row in activity)
        {
            if (!splitsByStock.TryGetValue(row.CommonStockId, out var splits))
                continue;
            if (row.ReusedSymbols.Any(symbol => HasSplitUnder(splits, symbol, earlierReportDate)))
            {
                row.SharesUnavailable = true;
                continue;
            }
            primaryTickers.TryGetValue(row.CommonStockId, out var primaryTicker);
            if (row.EquityListingId is { } listingId)
            {
                RestateProduct(
                    row,
                    currentReportDate,
                    previousReportDate,
                    ShareCountSplitScope.ForListedSeries(
                        splits,
                        primaryTicker,
                        productTickers.GetValueOrDefault(listingId, row.ProductTicker)
                    )
                );
                continue;
            }
            if (primaryTicker == null)
                throw new InvalidOperationException(
                    $"Cannot restate holdings activity for missing stock {row.CommonStockId}."
                );
            // Without the lines its totals are made of, nothing says which shares a split moved.
            if (row.ListingShares.Count == 0)
            {
                row.SharesUnavailable = splits.Any(split => Moves(split, earlierReportDate));
                continue;
            }

            RestateRow(row, currentReportDate, previousReportDate, primaryTicker, splits);
        }
    }

    // The symbol a product trades under today, which its splits are recorded with.
    private Task<Dictionary<Guid, string>> LoadProductTickers(
        IEnumerable<MarketWideStockActivity> rows,
        CancellationToken cancellationToken
    )
    {
        var listingIds = rows.Where(row => row.EquityListingId != null)
            .Select(row => row.EquityListingId.Value)
            .ToArray();
        return listingIds.Length == 0
            ? Task.FromResult(new Dictionary<Guid, string>())
            : _commonStockRepository
                .GetListings()
                .Where(listing => listingIds.Contains(listing.Id))
                .Select(listing => new { listing.Id, listing.Ticker })
                .ToDictionaryAsync(
                    listing => listing.Id,
                    listing => listing.Ticker,
                    cancellationToken
                );
    }

    private static bool HasSplitUnder(
        IReadOnlyList<StockSplit> splits,
        string symbol,
        DateOnly asOf
    ) =>
        splits.Any(split =>
            Moves(split, asOf)
            && (split.EquityListingId == null || split.Listing?.MarketCountryCode == "US")
            && string.Equals(
                split.EquityListingId == null ? split.PriceSeriesTicker : split.Listing.Ticker,
                symbol,
                StringComparison.OrdinalIgnoreCase
            )
        );

    private static bool Moves(StockSplit split, DateOnly asOf) =>
        SplitAdjustment.ShareCountFactor(asOf, [split]) != 1m;

    internal static void RestateProduct(
        MarketWideStockActivity row,
        DateOnly currentReportDate,
        DateOnly previousReportDate,
        IReadOnlyList<StockSplit> ownSplits
    )
    {
        var current = SplitAdjustment.ShareCountFactor(currentReportDate, ownSplits);
        var previous = SplitAdjustment.ShareCountFactor(previousReportDate, ownSplits);
        row.CurrentShares = SplitAdjustment.AdjustShareCount(row.CurrentShares, current);
        row.UnmatchedCurrentShares = SplitAdjustment.AdjustShareCount(
            row.UnmatchedCurrentShares,
            current
        );
        row.PreviousShares = SplitAdjustment.AdjustShareCount(row.PreviousShares, previous);
        row.UnmatchedPreviousShares = SplitAdjustment.AdjustShareCount(
            row.UnmatchedPreviousShares,
            previous
        );
    }

    // The unmatched parts restate on the same bases as the totals, so the matched delta stays a
    // difference of like-for-like share counts.
    internal static void RestateRow(
        MarketWideStockActivity row,
        DateOnly currentReportDate,
        DateOnly previousReportDate,
        string primaryTicker,
        IReadOnlyList<StockSplit> splits
    )
    {
        row.CurrentShares = RestateListingTotal(
            row.ListingShares,
            listing => listing.CurrentShares,
            currentReportDate,
            primaryTicker,
            splits
        );
        row.PreviousShares = RestateListingTotal(
            row.ListingShares,
            listing => listing.PreviousShares,
            previousReportDate,
            primaryTicker,
            splits
        );
        row.UnmatchedCurrentShares = RestateListingTotal(
            row.ListingShares,
            listing => listing.UnmatchedCurrentShares,
            currentReportDate,
            primaryTicker,
            splits
        );
        row.UnmatchedPreviousShares = RestateListingTotal(
            row.ListingShares,
            listing => listing.UnmatchedPreviousShares,
            previousReportDate,
            primaryTicker,
            splits
        );
    }

    public async Task RestateStockActivity(
        EquityIssuer stock,
        IReadOnlyList<StockQuarterlyActivity> activity,
        CancellationToken cancellationToken = default,
        NamedUsLine line = null
    )
    {
        if (activity.Count == 0)
            return;

        var splits = await EffectiveSplits(stock, cancellationToken, line);
        if (splits.Count == 0)
            return;

        foreach (var row in activity)
        {
            if (row.ListingShares.Count == 0)
                throw new InvalidOperationException(
                    $"Cannot restate holdings activity for {UsEquityDirectory.MainLine(stock).Ticker} without listing-share snapshots."
                );

            row.CurrentShares = RestateListingTotal(
                row.ListingShares,
                listing => listing.CurrentShares,
                row.ReportDate,
                UsEquityDirectory.MainLine(stock).Ticker,
                splits
            );
            row.PreviousShares = row.PreviousReportDate is { } previousReportDate
                ? RestateListingTotal(
                    row.ListingShares,
                    listing => listing.PreviousShares,
                    previousReportDate,
                    UsEquityDirectory.MainLine(stock).Ticker,
                    splits
                )
                : 0;
        }
    }

    // The splits RestateStockActivity applies, for callers that restate holder-level shares
    // beside those totals. A line named by its ID takes only its own.
    public async Task<List<StockSplit>> EffectiveSplits(
        EquityIssuer stock,
        CancellationToken cancellationToken = default,
        NamedUsLine line = null
    ) =>
        HoldingsLineScope.Splits(
            line,
            await _stockSplitRepository
                .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        );

    internal static long RestateListingTotal(
        IReadOnlyList<StockQuarterlyListingActivity> listingShares,
        Func<StockQuarterlyListingActivity, long> shares,
        DateOnly reportDate,
        string primaryTicker,
        IReadOnlyList<StockSplit> splits
    ) =>
        listingShares.Sum(listing =>
            SplitAdjustment.AdjustShareCount(
                shares(listing),
                reportDate,
                ShareCountSplitScope.ForListedSeries(
                    splits,
                    primaryTicker,
                    listing.PriceSeriesTicker
                )
            )
        );
}
