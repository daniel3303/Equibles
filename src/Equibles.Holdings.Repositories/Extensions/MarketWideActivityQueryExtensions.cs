using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.Repositories.Extensions;

// Market-wide 13F leaderboard buckets. The same four filter+order definitions are
// consumed by the holdings activity views, the CSV export, and the MCP tools, so they
// live here to keep a single source of truth for what each bucket means. Buys and sells
// compare only filers with a 13F in both quarters (see MarketWideStockActivity.DeltaShares);
// the expressions are spelled out so the IQueryable overloads translate.
// IQueryable overloads translate to SQL over the issuer aggregates, whose rows name no product;
// IEnumerable overloads serve the rankings, which are read once and split in memory. Their orders
// end in issuer and then listing, since the funds of one trust tie often.
public static class MarketWideActivityQueryExtensions
{
    public static IQueryable<MarketWideStockActivity> TopBuyers(
        this IQueryable<MarketWideStockActivity> source
    ) =>
        source
            .Where(a =>
                a.CurrentShares - a.UnmatchedCurrentShares
                > a.PreviousShares - a.UnmatchedPreviousShares
            )
            .OrderByDescending(a =>
                (a.CurrentValue - a.UnmatchedCurrentValue)
                - (a.PreviousValue - a.UnmatchedPreviousValue)
            )
            .ThenBy(a => a.CommonStockId);

    public static IEnumerable<MarketWideStockActivity> TopBuyers(
        this IEnumerable<MarketWideStockActivity> source
    ) =>
        source
            .Where(a =>
                !a.SharesUnavailable
                && a.CurrentShares - a.UnmatchedCurrentShares
                    > a.PreviousShares - a.UnmatchedPreviousShares
            )
            .OrderByDescending(a =>
                (a.CurrentValue - a.UnmatchedCurrentValue)
                - (a.PreviousValue - a.UnmatchedPreviousValue)
            )
            .ThenBy(a => a.CommonStockId)
            .ThenBy(a => a.EquityListingId);

    public static IQueryable<MarketWideStockActivity> TopSellers(
        this IQueryable<MarketWideStockActivity> source
    ) =>
        source
            .Where(a =>
                a.CurrentShares - a.UnmatchedCurrentShares
                < a.PreviousShares - a.UnmatchedPreviousShares
            )
            .OrderBy(a =>
                (a.CurrentValue - a.UnmatchedCurrentValue)
                - (a.PreviousValue - a.UnmatchedPreviousValue)
            )
            .ThenBy(a => a.CommonStockId);

    public static IEnumerable<MarketWideStockActivity> TopSellers(
        this IEnumerable<MarketWideStockActivity> source
    ) =>
        source
            .Where(a =>
                !a.SharesUnavailable
                && a.CurrentShares - a.UnmatchedCurrentShares
                    < a.PreviousShares - a.UnmatchedPreviousShares
            )
            .OrderBy(a =>
                (a.CurrentValue - a.UnmatchedCurrentValue)
                - (a.PreviousValue - a.UnmatchedPreviousValue)
            )
            .ThenBy(a => a.CommonStockId)
            .ThenBy(a => a.EquityListingId);

    public static IQueryable<MarketWideStockChurn> NewPositions(
        this IQueryable<MarketWideStockChurn> source
    ) =>
        source
            .Where(c => c.NewFilerCount > 0)
            .OrderByDescending(c => c.NewFilerCount)
            .ThenBy(c => c.CommonStockId);

    public static IEnumerable<MarketWideStockChurn> NewPositions(
        this IEnumerable<MarketWideStockChurn> source
    ) =>
        source
            .Where(c => c.NewFilerCount > 0)
            .OrderByDescending(c => c.NewFilerCount)
            .ThenBy(c => c.CommonStockId)
            .ThenBy(c => c.EquityListingId);

    public static IQueryable<MarketWideStockChurn> SoldOutPositions(
        this IQueryable<MarketWideStockChurn> source
    ) =>
        source
            .Where(c => c.SoldOutFilerCount > 0)
            .OrderByDescending(c => c.SoldOutFilerCount)
            .ThenBy(c => c.CommonStockId);

    public static IEnumerable<MarketWideStockChurn> SoldOutPositions(
        this IEnumerable<MarketWideStockChurn> source
    ) =>
        source
            .Where(c => c.SoldOutFilerCount > 0)
            .OrderByDescending(c => c.SoldOutFilerCount)
            .ThenBy(c => c.CommonStockId)
            .ThenBy(c => c.EquityListingId);
}
