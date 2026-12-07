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
}
