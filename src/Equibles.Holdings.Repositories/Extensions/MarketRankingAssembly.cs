using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.Repositories.Extensions;

/// <summary>
/// Builds a quarter's ranking rows from its aggregates. The worker stores what this returns and
/// the read computes a quarter nobody has ranked with it, so the two cannot drift apart.
/// </summary>
public static class MarketRankingAssembly
{
    /// <summary>
    /// The issuer row itself for an issuer without an exchange-traded product, else one row per
    /// product and one for its other lines. Shares come from the listing rows, already on one split
    /// basis, except where a symbol has named more than one security. A position whose security
    /// nothing settles has no row here; the issuer and listing rows still count it.
    /// </summary>
    public static List<StockQuarterlyRankingActivity> Rank(
        IEnumerable<(MarketWideStockActivity Activity, MarketWideStockChurn Churn)> issuers,
        IEnumerable<StockQuarterlyListingActivity> listings,
        ProductActivitySet products,
        DateOnly reportDate,
        DateOnly? previousReportDate,
        bool isCombined,
        DateTime computedAt
    )
    {
        var productsByIssuer = products.Rows.ToLookup(row => row.EquityIssuerId);
        var listingsByIssuer = listings.ToLookup(row => row.EquityIssuerId);

        var rows = new List<StockQuarterlyRankingActivity>();
        foreach (var (activity, churn) in issuers)
        {
            var issuerId = activity.CommonStockId;
            if (!products.IssuerIds.Contains(issuerId))
            {
                rows.Add(
                    new StockQuarterlyRankingActivity
                    {
                        EquityIssuerId = issuerId,
                        CurrentShares = activity.CurrentShares,
                        PreviousShares = activity.PreviousShares,
                        CurrentValue = activity.CurrentValue,
                        PreviousValue = activity.PreviousValue,
                        UnmatchedCurrentShares = activity.UnmatchedCurrentShares,
                        UnmatchedPreviousShares = activity.UnmatchedPreviousShares,
                        UnmatchedCurrentValue = activity.UnmatchedCurrentValue,
                        UnmatchedPreviousValue = activity.UnmatchedPreviousValue,
                        CurrentFilerCount = activity.CurrentFilerCount,
                        PreviousFilerCount = activity.PreviousFilerCount,
                        NewFilerCount = churn?.NewFilerCount ?? 0,
                        SoldOutFilerCount = churn?.SoldOutFilerCount ?? 0,
                    }
                );
                continue;
            }

            // A product symbol without a row of its own stays out of the other lines: its
            // positions are the ones no security could be named for.
            var sharesBySymbol = listingsByIssuer[issuerId]
                .ToLookup(listing =>
                    products.Symbols.Contains((issuerId, listing.PriceSeriesTicker))
                        ? listing.PriceSeriesTicker
                        : null
                );
            rows.AddRange(
                productsByIssuer[issuerId]
                    .Select(product =>
                    {
                        var symbol = sharesBySymbol[product.ProductTicker];
                        var shares =
                            product.Shares
                            ?? new ProductShares(
                                symbol.Sum(listing => listing.CurrentShares),
                                symbol.Sum(listing => listing.PreviousShares),
                                symbol.Sum(listing => listing.UnmatchedCurrentShares),
                                symbol.Sum(listing => listing.UnmatchedPreviousShares)
                            );
                        return new StockQuarterlyRankingActivity
                        {
                            EquityIssuerId = issuerId,
                            EquityListingId = product.EquityListingId,
                            ProductTicker = product.ProductTicker,
                            CurrentShares = shares.Current,
                            PreviousShares = shares.Previous,
                            CurrentValue = product.CurrentValue,
                            PreviousValue = product.PreviousValue,
                            UnmatchedCurrentShares = shares.UnmatchedCurrent,
                            UnmatchedPreviousShares = shares.UnmatchedPrevious,
                            UnmatchedCurrentValue = product.UnmatchedCurrentValue,
                            UnmatchedPreviousValue = product.UnmatchedPreviousValue,
                            CurrentFilerCount = product.CurrentFilerCount,
                            PreviousFilerCount = product.PreviousFilerCount,
                            NewFilerCount = product.NewFilerCount,
                            SoldOutFilerCount = product.SoldOutFilerCount,
                        };
                    })
            );
        }
        foreach (var row in rows)
        {
            row.ReportDate = reportDate;
            row.PreviousReportDate = previousReportDate;
            row.IsCombined = isCombined;
            row.ComputedAt = computedAt;
        }
        return rows;
    }

    /// <summary>
    /// Replaces the open window's issuer share totals with the sums of their listing rows, which
    /// restate a position carried across a split onto the current quarter's basis.
    /// </summary>
    public static void TakeListingTotals(
        IEnumerable<MarketWideStockActivity> issuers,
        IEnumerable<StockQuarterlyListingActivity> listings
    )
    {
        var listingsByIssuer = listings.ToLookup(row => row.EquityIssuerId);
        foreach (var issuer in issuers)
        {
            if (!listingsByIssuer.Contains(issuer.CommonStockId))
                throw new InvalidOperationException(
                    $"Combined holdings activity for stock {issuer.CommonStockId} has no listing-share rows."
                );
            var lines = listingsByIssuer[issuer.CommonStockId];
            issuer.CurrentShares = lines.Sum(row => row.CurrentShares);
            issuer.PreviousShares = lines.Sum(row => row.PreviousShares);
            issuer.UnmatchedCurrentShares = lines.Sum(row => row.UnmatchedCurrentShares);
            issuer.UnmatchedPreviousShares = lines.Sum(row => row.UnmatchedPreviousShares);
        }
    }

    /// <summary>
    /// The rows as a ranking, each company row with the lines its totals are made of: every symbol
    /// but the products', so a fund's shares never get into the company when a split restates it.
    /// </summary>
    public static MarketRanking ToRanking(
        IReadOnlyCollection<StockQuarterlyRankingActivity> rows,
        IEnumerable<StockQuarterlyListingActivity> listings,
        IReadOnlySet<(Guid EquityIssuerId, string Ticker)> productSymbols,
        IReadOnlyCollection<(Guid EquityIssuerId, string Ticker)> reusedSymbols
    )
    {
        // The stamp ties the lines to the generation they were ranked in.
        var lines = listings
            .Where(listing =>
                !productSymbols.Contains((listing.EquityIssuerId, listing.PriceSeriesTicker))
            )
            .ToLookup(listing => (listing.EquityIssuerId, listing.ComputedAt));
        var reused = reusedSymbols.ToLookup(
            symbol => symbol.EquityIssuerId,
            symbol => symbol.Ticker
        );
        var activity = rows.Select(row =>
            {
                var ranked = row.ToActivity();
                var ofIssuer = reused[row.EquityIssuerId].ToList();
                if (row.EquityListingId != null)
                {
                    ranked.ReusedSymbols = ofIssuer
                        .Where(symbol => symbol == row.ProductTicker)
                        .ToList();
                    return ranked;
                }
                ranked.ReusedSymbols = ofIssuer;
                var own = lines[(row.EquityIssuerId, row.ComputedAt)].ToList();
                if (AddUp(own, row))
                    ranked.ListingShares = own;
                return ranked;
            })
            .ToList();
        return new MarketRanking(activity, rows.Select(row => row.ToChurn()).ToList());
    }

    private static bool AddUp(
        List<StockQuarterlyListingActivity> lines,
        StockQuarterlyRankingActivity row
    ) =>
        lines.Sum(line => line.CurrentShares) == row.CurrentShares
        && lines.Sum(line => line.PreviousShares) == row.PreviousShares
        && lines.Sum(line => line.UnmatchedCurrentShares) == row.UnmatchedCurrentShares
        && lines.Sum(line => line.UnmatchedPreviousShares) == row.UnmatchedPreviousShares;
}
