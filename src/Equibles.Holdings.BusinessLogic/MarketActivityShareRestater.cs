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

        var primaryLines = await _commonStockRepository
            .GetCurrentUsDirectoryByIds(stockIds)
            .AsNoTracking()
            .Select(stock => new
            {
                stock.Id,
                ListingId = UsEquityDirectory.MainLine(stock).Id,
                UsEquityDirectory.MainLine(stock).Ticker,
            })
            .ToDictionaryAsync(stock => stock.Id, cancellationToken);
        var splitsByStock = (
            await _stockSplitRepository
                .GetEffective(DateOnly.FromDateTime(DateTime.UtcNow))
                .AsNoTracking()
                .Where(split => stockIds.Contains(split.EquityIssuerId))
                .ToListAsync(cancellationToken)
        )
            .GroupBy(split => split.EquityIssuerId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<StockSplit>)group.ToList());
        var symbolOwners = await LoadSymbolOwners(
            splitsByStock
                .Where(issuer => issuer.Value.Any(NamesOnlyASymbol))
                .Select(issuer => issuer.Key)
                .ToArray(),
            cancellationToken
        );

        var earlierReportDate =
            previousReportDate < currentReportDate ? previousReportDate : currentReportDate;
        foreach (var row in activity)
        {
            if (!splitsByStock.TryGetValue(row.CommonStockId, out var splits))
                continue;
            primaryLines.TryGetValue(row.CommonStockId, out var primary);
            if (row.EquityListingId is { } listingId)
            {
                var own = ProductSplits(
                    row.ProductTicker,
                    listingId,
                    primary?.ListingId == listingId,
                    splits,
                    symbolOwners[row.CommonStockId].ToList(),
                    earlierReportDate
                );
                if (own == null)
                    row.SharesUnavailable = true;
                else
                    RestateProduct(row, currentReportDate, previousReportDate, own);
                continue;
            }
            if (primary == null)
                throw new InvalidOperationException(
                    $"Cannot restate holdings activity for missing stock {row.CommonStockId}."
                );
            if (row.ReusedSymbols.Any(symbol => HasSplitUnder(splits, symbol, earlierReportDate)))
            {
                row.SharesUnavailable = true;
                continue;
            }
            // Shares no line states stand while none of the lines splits, and have no basis after.
            if (row.HasUnlistedShares || row.ListingShares.Count == 0)
            {
                row.SharesUnavailable = row
                    .ListingShares.Select(line => line.PriceSeriesTicker)
                    .Append(primary.Ticker)
                    .Any(symbol =>
                        SplitAdjustment.ShareCountFactor(
                            earlierReportDate,
                            ShareCountSplitScope.ForListedSeries(splits, primary.Ticker, symbol)
                        ) != 1m
                    );
                continue;
            }

            RestateRow(row, currentReportDate, previousReportDate, primary.Ticker, splits);
        }
    }

    private readonly record struct SymbolOwner(Guid ListingId, Guid SecurityId, string Ticker);

    private static bool NamesOnlyASymbol(StockSplit split) =>
        split.EquityListingId == null && split.PriceSeriesTicker != null;

    // Which security holds or held each US symbol, for the splits that name a symbol alone.
    private async Task<ILookup<Guid, SymbolOwner>> LoadSymbolOwners(
        Guid[] issuerIds,
        CancellationToken cancellationToken
    )
    {
        if (issuerIds.Length == 0)
            return Enumerable.Empty<SymbolOwner>().ToLookup(_ => Guid.Empty);
        var listings = await _commonStockRepository
            .GetListings()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new
            {
                listing.Id,
                listing.EquitySecurityId,
                listing.Security.EquityIssuerId,
                listing.Ticker,
            })
            .ToListAsync(cancellationToken);
        return listings.ToLookup(
            listing => listing.EquityIssuerId,
            listing => new SymbolOwner(listing.Id, listing.EquitySecurityId, listing.Ticker)
        );
    }

    // The splits of a product's own listing: those that name it, whatever symbol either has had,
    // and those that name only the symbol it was ranked under or trades under today. Null when such
    // a symbol is or was another security's of the issuer too, since the split may be that one's.
    private static List<StockSplit> ProductSplits(
        string rankedTicker,
        Guid listingId,
        bool primary,
        IReadOnlyList<StockSplit> splits,
        IReadOnlyList<SymbolOwner> symbolOwners,
        DateOnly asOf
    )
    {
        var own = ShareCountSplitScope.ForListedSeries(splits, listingId, primary);
        if (symbolOwners.Count == 0)
            return own;

        var listing = symbolOwners.FirstOrDefault(owner => owner.ListingId == listingId);
        var unnamed = splits
            .Where(split =>
                NamesOnlyASymbol(split)
                && (
                    SameSymbol(split.PriceSeriesTicker, rankedTicker)
                    || SameSymbol(split.PriceSeriesTicker, listing.Ticker)
                )
            )
            .ToList();
        var mayBeAnothers = unnamed.Any(split =>
            Moves(split, asOf)
            && symbolOwners.Any(owner =>
                owner.SecurityId != listing.SecurityId
                && SameSymbol(owner.Ticker, split.PriceSeriesTicker)
            )
        );
        if (mayBeAnothers)
            return null;
        // One event can be recorded both ways; the row that names the listing stands.
        var named = own.Select(split => split.EffectiveDate).ToHashSet();
        return own.Concat(
                unnamed
                    .Where(split => !named.Contains(split.EffectiveDate))
                    .DistinctBy(split => split.EffectiveDate)
            )
            .ToList();
    }

    private static bool HasSplitUnder(
        IReadOnlyList<StockSplit> splits,
        string symbol,
        DateOnly asOf
    ) =>
        splits.Any(split =>
            Moves(split, asOf)
            && (split.EquityListingId == null || split.Listing?.MarketCountryCode == "US")
            && SameSymbol(
                split.EquityListingId == null ? split.PriceSeriesTicker : split.Listing.Ticker,
                symbol
            )
        );

    private static bool SameSymbol(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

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
