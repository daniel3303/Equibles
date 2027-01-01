using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories;

/// <summary>
/// The order in which the rows of one holder's one security in one filing tell its balance. Filings
/// list trades by day, but some list a later day's sale between two of an earlier day and state the
/// balances down the page (0001628280-25-055938: 5, 8, 5 December). Read by day, the last of those
/// balances starts nowhere and its shares count twice.
/// </summary>
public static class InsiderFilingOrder
{
    /// <summary>
    /// Orders the rows by trade day (<see cref="InsiderTradingQueryOrderExtensions.OrderOldestFirst"/>),
    /// or as the form lists them where the filed amounts prove every step of that order and not of the
    /// other. Holding lines come last, as they state what is left after the trades.
    /// </summary>
    /// <param name="rows">
    /// Rows of one accession, one security and class, one ownership form, one holder, all citing the
    /// same footnotes on the holder and on the balance: two vehicles in one call would prove nothing.
    /// </param>
    public static InsiderFilingRows Of(IEnumerable<InsiderTransaction> rows)
    {
        var all = rows.ToList();
        var holdings = all.Where(IsHolding).OrderOldestFirst();
        var byDay = all.Where(row => !IsHolding(row)).OrderOldestFirst().ToList();
        var asListed = byDay.OrderBy(row => row.TransactionOrder).ToList();
        if (byDay.SequenceEqual(asListed))
            return new InsiderFilingRows([.. byDay, .. holdings], false, false);

        var (dayProven, listProven) = (IsProven(byDay), IsProven(asListed));
        if (listProven && !dayProven)
            return new InsiderFilingRows([.. asListed, .. holdings], true, false);
        return new InsiderFilingRows(
            [.. byDay, .. holdings],
            false,
            dayProven == listProven && byDay[^1].SharesOwnedAfter != asListed[^1].SharesOwnedAfter
        );
    }

    // Every trade starts exactly where the one before it ended. A row stored with no shares proves
    // nothing: its amount may be missing. No rounding is allowed for, as elsewhere, since here a near
    // miss would turn the order round.
    private static bool IsProven(List<InsiderTransaction> trades) =>
        trades.TrueForAll(trade => trade.Shares > 0)
        && trades
            .Zip(trades.Skip(1))
            .All(step =>
                InsiderPositionBalances.BalanceBefore(step.Second) == step.First.SharesOwnedAfter
            );

    private static bool IsHolding(InsiderTransaction row) =>
        row.TransactionCode == TransactionCode.Holding;
}

/// <summary>Rows in the order that tells their balance.</summary>
/// <param name="Rows">Trades first, then holding lines.</param>
/// <param name="FollowsForm">The form's own order was proven and the trade days' was not.</param>
/// <param name="IsUndecided">
/// The two orders close at different balances and the amounts prove both or neither. Counted for us,
/// never shown: the days decided.
/// </param>
public sealed record InsiderFilingRows(
    List<InsiderTransaction> Rows,
    bool FollowsForm,
    bool IsUndecided
);
