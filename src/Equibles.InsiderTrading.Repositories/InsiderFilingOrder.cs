using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;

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
    /// Rows of one accession, one security, one ownership form and one holder, all citing the same
    /// footnotes on the holder and on the balance. Rows that are not one such set prove nothing and
    /// come back by day.
    /// </param>
    public static InsiderFilingRows Of(IEnumerable<InsiderTransaction> rows)
    {
        var all = rows.ToList();
        var byDay = ByDay(all);
        var tradesByDay = byDay.Where(row => !IsHolding(row)).ToList();
        var asListed = tradesByDay.OrderBy(row => row.TransactionOrder).ToList();
        if (tradesByDay.SequenceEqual(asListed) || all.Select(SetOf).Distinct().Skip(1).Any())
            return new InsiderFilingRows(byDay, false, false);

        var (dayProven, listProven) = (IsProven(tradesByDay), IsProven(asListed));
        if (listProven && !dayProven)
            return new InsiderFilingRows([.. asListed, .. byDay.Where(IsHolding)], true, false);
        return new InsiderFilingRows(
            byDay,
            false,
            dayProven == listProven
                && tradesByDay[^1].SharesOwnedAfter != asListed[^1].SharesOwnedAfter
        );
    }

    /// <summary>The trades by day, then the holding lines.</summary>
    internal static List<InsiderTransaction> ByDay(IEnumerable<InsiderTransaction> rows) =>
        rows.OrderOldestFirst().OrderBy(IsHolding).ToList();

    /// <summary>
    /// The rows that can tell one balance together. Another footnote can name another vehicle under the
    /// same text, so rows are only ever put in order among those that cite the same ones.
    /// </summary>
    internal static object SetOf(InsiderTransaction row) =>
        (
            row.AccessionNumber,
            row.SecurityKind,
            InsiderHolderNames.Words(row.SecurityTitle),
            row.OwnershipNature,
            Holder: InsiderHolderNames.Holder(row.NatureOfOwnership),
            NoteMarks: InsiderHolderNames.NoteMarks(row.NatureOfOwnership),
            NatureNotes: Cited(row.OwnershipNatureFootnoteIds),
            BalanceNotes: Cited(row.BalanceFootnoteIds)
        );

    private static string Cited(List<string> footnotes) =>
        string.Join(',', (footnotes ?? []).Order(StringComparer.Ordinal));

    // Every trade starts exactly where the one before it ended. No rounding is allowed for, as
    // elsewhere, since here a near miss would turn the order round.
    private static bool IsProven(List<InsiderTransaction> trades) =>
        trades.TrueForAll(StatesWholeAmounts)
        && trades
            .Zip(trades.Skip(1))
            .All(step =>
                InsiderPositionBalances.BalanceBefore(step.Second) == step.First.SharesOwnedAfter
            );

    // Whether the stored amounts are the filed ones. An amount that is missing is stored as 0, as is a
    // stated 0, so neither proves anything, read from the document or from the database alike. A row
    // still carrying its document's amounts (FiledTerms) must state both, without a fraction: storing
    // cuts one off. That last one cannot be told from a stored row.
    private static bool StatesWholeAmounts(InsiderTransaction trade) =>
        trade.Shares > 0
        && trade.SharesOwnedAfter > 0
        && (
            trade.FiledTerms == null
            || (
                trade.FiledShares == trade.Shares
                && trade.FiledSharesAfter == trade.SharesOwnedAfter
            )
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
