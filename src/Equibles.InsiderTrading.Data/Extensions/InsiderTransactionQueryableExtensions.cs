using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Data.Extensions;

public static class InsiderTransactionQueryableExtensions
{
    /// <summary>
    /// Drops non-transaction rows (<see cref="TransactionCode.Holding"/> and
    /// <see cref="TransactionCode.IngestMarker"/>) from a transaction query.
    /// Holdings are parsed from Form 3/4/5 holding elements and
    /// carry the insider's whole position in <see cref="InsiderTransaction.Shares"/>
    /// with no price, so listing them next to trades reads as a phantom acquisition
    /// of the entire stake. Apply on transaction lists and dollar-volume boards;
    /// never on ownership summaries (which read the position) or the reprocess
    /// (which re-tags the rows). Aggregates already filtered to Purchase/Sale don't
    /// need it — a Holding row is neither.
    /// </summary>
    public static IQueryable<InsiderTransaction> ExcludeHoldings(
        this IQueryable<InsiderTransaction> query
    )
    {
        return query.Where(t =>
            t.TransactionCode != TransactionCode.Holding
            && t.TransactionCode != TransactionCode.IngestMarker
        );
    }

    /// <summary>
    /// Drops rows an earlier filing by the same reporting owner already reported
    /// (<see cref="InsiderTransaction.RepeatOfAccessionNumber"/>), so each trade is listed and
    /// summed once. Apply on every trade list, count and sum; never on ownership summaries or
    /// position reads, which take a filing's balances whether or not its trades repeat.
    /// </summary>
    public static IQueryable<InsiderTransaction> ExcludeRepeatedReports(
        this IQueryable<InsiderTransaction> query
    )
    {
        return query.Where(t => t.RepeatOfAccessionNumber == null);
    }

    /// <summary>
    /// Related owners (a fund, its general partner, a director who manages it) each file a Form 4
    /// for one trade, matching on date, code, shares, price and post-trade holding. Indirect copies
    /// are dropped behind a Direct report, or behind the lowest-accession Indirect one; Direct rows
    /// always count, so unrelated insiders buying identical allotments are never merged.
    /// </summary>
    public static IQueryable<InsiderTransaction> ExcludeRelatedOwnerDuplicates(
        this IQueryable<InsiderTransaction> query
    ) => ExcludeRelatedOwnerDuplicates(query, openMarketOnly: false);

    /// <summary>
    /// <see cref="ExcludeRelatedOwnerDuplicates(IQueryable{InsiderTransaction})"/> on open-market
    /// purchases and sales only. Directors given equal awards, each held through its own plan or
    /// trustee, match on every field yet are separate transactions, so every other code keeps every
    /// row: hiding a real grant is worse than listing a related owner's grant twice.
    /// </summary>
    public static IQueryable<InsiderTransaction> ExcludeRelatedOwnerOpenMarketDuplicates(
        this IQueryable<InsiderTransaction> query
    ) => ExcludeRelatedOwnerDuplicates(query, openMarketOnly: true);

    private static IQueryable<InsiderTransaction> ExcludeRelatedOwnerDuplicates(
        IQueryable<InsiderTransaction> query,
        bool openMarketOnly
    )
    {
        var counted = query;
        return counted.Where(r =>
            r.OwnershipNature == OwnershipNature.Direct
            || (
                openMarketOnly
                && r.TransactionCode != TransactionCode.Purchase
                && r.TransactionCode != TransactionCode.Sale
            )
            || !counted.Any(s =>
                s.InsiderOwnerId != r.InsiderOwnerId
                && s.EquityIssuerId == r.EquityIssuerId
                && s.TransactionDate == r.TransactionDate
                && s.TransactionCode == r.TransactionCode
                && s.Shares == r.Shares
                && s.PricePerShare == r.PricePerShare
                && s.SharesOwnedAfter == r.SharesOwnedAfter
                && (
                    s.OwnershipNature == OwnershipNature.Direct
                    || s.AccessionNumber.CompareTo(r.AccessionNumber) < 0
                    || (
                        s.AccessionNumber == r.AccessionNumber
                        && s.TransactionOrder < r.TransactionOrder
                    )
                )
            )
        );
    }
}
