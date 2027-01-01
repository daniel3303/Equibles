using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;
using Equibles.InsiderTrading.Repositories.Models;

namespace Equibles.InsiderTrading.Repositories;

/// <summary>
/// Splits one filing's rows into the balances it reports. Direct holdings of a security are one
/// balance. Indirect rows are grouped by their filed nature of ownership, and within a group a row
/// continues the balance its trade started from (shares owned after, less the shares acquired or
/// plus those disposed); a holding row is a separate balance unless it repeats one. Footnote ids
/// only break ties: filers attach one-off footnotes to single trades of one vehicle. A holding
/// line whose balance footnotes share nothing with the footnotes on the balance it equals names
/// another vehicle. A trade that continues a balance stays on it whatever its balance footnotes
/// say, since they often explain a jump; one that continues none starts its own balance when it
/// opens a position, or when its balance footnotes share none with the newest balance's and a
/// later trade continues that balance.
/// </summary>
public static class InsiderPositionBalances
{
    // Fractional share counts are rounded on their own, so a continued balance may be off by one.
    private const long RoundingTolerance = 1;

    public static InsiderPositionClosings Resolve(IEnumerable<InsiderTransaction> rows)
    {
        var (balances, ambiguous, undecided) = Split(rows);
        return new InsiderPositionClosings(
            balances.Select(balance => balance.Closing).ToList(),
            ambiguous
        )
        {
            UndecidedOrders = undecided,
        };
    }

    /// <summary>
    /// The same balances with every row behind each, for a reader that follows a balance from one
    /// filing to the next.
    /// </summary>
    internal static List<InsiderPositionBalance> ResolveBalances(
        IEnumerable<InsiderTransaction> rows
    ) =>
        Split(rows)
            .Balances.Select(balance => new InsiderPositionBalance(
                balance.Closing,
                balance.Rows,
                balance.FollowsForm
            ))
            .ToList();

    /// <summary>
    /// The holding each row belongs to among the balances <see cref="Resolve"/> closes, by row id,
    /// for one owner's rows of one filing. A security held directly, and indirect rows that name no
    /// vehicle, are one holding each, named null. Any other holding is named by its vehicle as filed
    /// (its nature of ownership); where one stated vehicle holds several balances, each adds the
    /// footnotes its first row cites ("See Footnotes (F1, F2, F3)"), or its place among them
    /// ("By Trust (holding 2 of 3)") when those are cited alike.
    /// </summary>
    public static Dictionary<Guid, string> Holdings(IEnumerable<InsiderTransaction> rows) =>
        Split(rows)
            .Balances.SelectMany(balance => balance.Rows.Select(row => (row.Id, balance.Holding)))
            .ToDictionary(entry => entry.Id, entry => entry.Holding);

    /// <summary>
    /// The balances of one filing that are read in the order the form lists their trades, which its
    /// exact amounts prove (<see cref="InsiderFilingOrder"/>), each with its rows in that order.
    /// </summary>
    public static List<List<InsiderTransaction>> ReadAsListed(
        IEnumerable<InsiderTransaction> rows
    ) =>
        Split(rows)
            .Balances.Where(balance => balance.FollowsForm)
            .Select(balance => balance.Rows)
            .ToList();

    /// <summary>How many holdings close differently by day and as listed, with no proof for one.</summary>
    internal static int UndecidedOrders(IEnumerable<InsiderTransaction> rows) =>
        Split(rows).UndecidedOrders;

    private static (List<Balance> Balances, bool Ambiguous, int UndecidedOrders) Split(
        IEnumerable<InsiderTransaction> filed
    )
    {
        var rows = filed.ToList();
        // Footnotes and row numbers mean something only inside one filing.
        var severalFilings = rows.Select(t => t.AccessionNumber).Distinct().Skip(1).Any();
        var balances = new List<Balance>();
        var ambiguous = false;
        var undecided = 0;
        foreach (
            // "Common stock" on one row and "Common Stock" on the next are one security.
            var security in rows.GroupBy(t =>
                (Title: InsiderHolderNames.Words(t.SecurityTitle), t.OwnershipNature)
            )
        )
        {
            if (security.Key.OwnershipNature == OwnershipNature.Direct)
            {
                var direct = severalFilings ? null : ProvenOrder(security, ref undecided);
                balances.Add(
                    direct == null
                        ? new Balance(
                            [.. security],
                            security.OrderCurrentPositionFirst().First(),
                            null
                        )
                        : new Balance(
                            direct,
                            direct.Last(row => row.TransactionCode != TransactionCode.Holding),
                            null,
                            FollowsForm: true
                        )
                );
                continue;
            }

            foreach (
                var vehicle in security.GroupBy(t =>
                    (Unnamed: IsUnnamed(t), Nature: HolderKey(t, severalFilings))
                )
            )
            {
                var asListed = new HashSet<InsiderTransaction>();
                var ordered = severalFilings
                    ? vehicle.OrderOldestFirst().ToList()
                    : InOrder(vehicle, asListed, ref undecided);
                var chains = Chain(ordered, out var guessed);
                if (vehicle.Key.Unnamed)
                {
                    // Rows parsed before vehicles were recorded keep one balance, the newest.
                    balances.Add(
                        asListed.Count == ordered.Count
                            ? new Balance(ordered, ordered[^1], null, FollowsForm: true)
                            : new Balance(
                                ordered,
                                vehicle.OrderCurrentPositionFirst().First(),
                                null
                            )
                    );
                    ambiguous |= guessed || chains.Count > 1;
                    continue;
                }

                var keys = chains.Select(chain => FootnoteKey(chain[0])).ToList();
                var alike = keys.Distinct().Count() < keys.Count;
                balances.AddRange(
                    chains.Select(
                        (chain, index) =>
                            new Balance(
                                chain,
                                chain[^1],
                                Name(ordered[0].NatureOfOwnership, chains, index, alike),
                                asListed.Contains(chain[0])
                            )
                    )
                );
                ambiguous |= guessed || alike;
            }
        }

        return (balances, ambiguous, undecided);
    }

    // One filing's rows of one holder in the order that tells its balance. Rows citing other footnotes
    // can be another vehicle under the same name, so each such set is ordered alone and keeps the
    // places it takes by day.
    internal static List<InsiderTransaction> InOrder(
        IEnumerable<InsiderTransaction> rows,
        HashSet<InsiderTransaction> asListed,
        ref int undecided
    )
    {
        var byDay = InsiderFilingOrder.ByDay(rows);
        var ordered = byDay.ToArray();
        foreach (var cited in byDay.GroupBy(InsiderFilingOrder.SetOf).ToList())
        {
            var own = InsiderFilingOrder.Of(cited);
            if (own.IsUndecided)
                undecided++;
            if (!own.FollowsForm)
                continue;
            var places = cited.Select(row => byDay.IndexOf(row)).Order().ToList();
            for (var index = 0; index < places.Count; index++)
                ordered[places[index]] = own.Rows[index];
            asListed.UnionWith(own.Rows);
        }
        return WithOpeningLines([.. ordered]);
    }

    // A holding line states what is left after the trades, so it stands behind them. One whose balance
    // no trade ends at, and that a trade listed below it starts from, opened that trade's balance.
    private static List<InsiderTransaction> WithOpeningLines(List<InsiderTransaction> rows)
    {
        var trades = rows.Where(row => row.TransactionCode != TransactionCode.Holding).ToList();
        foreach (var line in rows.Except(trades).ToList())
        {
            if (trades.Exists(trade => IsClose(trade.SharesOwnedAfter, line.SharesOwnedAfter)))
                continue;
            var opened = trades.Find(trade =>
                trade.TransactionOrder > line.TransactionOrder
                && IsClose(BalanceBefore(trade), line.SharesOwnedAfter)
            );
            if (opened == null)
                continue;
            rows.Remove(line);
            rows.Insert(rows.IndexOf(opened), line);
        }
        return rows;
    }

    private static bool IsClose(long first, long second) =>
        Math.Abs(first - second) <= RoundingTolerance;

    // Shares held directly are one balance, so only an order proven for all of its rows closes it.
    private static List<InsiderTransaction> ProvenOrder(
        IEnumerable<InsiderTransaction> rows,
        ref int undecided
    )
    {
        var order = InsiderFilingOrder.Of(rows);
        if (order.IsUndecided)
            undecided++;
        return order.FollowsForm ? order.Rows : null;
    }

    // "By Trust" and "Trust" are one holder on any rows; "Trust (1)" and "Trust (2)" are two in the
    // filing that numbers them.
    internal static string HolderKey(InsiderTransaction row, bool severalFilings)
    {
        var nature = row.NatureOfOwnership;
        var holder = InsiderHolderNames.Holder(nature);
        // "See footnote (1)" and "See Footnotes" name nobody: balances and footnotes tell them apart.
        if (holder.Length == 0)
            return InsiderHolderNames.PointsAtNotes(InsiderHolderNames.Vehicle(nature))
                ? PointerKey
                : InsiderHolderNames.Words(nature);
        return severalFilings ? holder : $"{holder}|{InsiderHolderNames.NoteMarks(nature)}";
    }

    // The vehicle as filed, with what sets a balance apart when the vehicle holds several or is
    // named by footnotes alone. Footnote ids are shown in document order.
    private static string Name(
        string nature,
        List<List<InsiderTransaction>> chains,
        int index,
        bool alike
    )
    {
        var stated = string.IsNullOrWhiteSpace(nature) ? null : nature.Trim();
        if (stated != null && chains.Count == 1)
            return stated;
        var marks = chains[index][0].OwnershipNatureFootnoteIds ?? [];
        if (alike || marks.Count == 0)
            return stated != null
                ? $"{stated} (holding {index + 1} of {chains.Count})"
                : $"Holding {index + 1} of {chains.Count}";
        var cited = string.Join(", ", marks);
        return stated != null ? $"{stated} ({cited})" : $"Footnotes {cited}";
    }

    /// <summary>The balances rows of one wording run through, each in filing order.</summary>
    internal static List<List<InsiderTransaction>> Chains(List<InsiderTransaction> rows) =>
        Chain(rows, out _);

    // Each chain is one vehicle's rows in filing order; its last row holds the closing balance.
    private static List<List<InsiderTransaction>> Chain(
        List<InsiderTransaction> rows,
        out bool guessed
    )
    {
        guessed = false;
        var chains = new List<List<InsiderTransaction>>();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var key = FootnoteKey(row);
            List<InsiderTransaction> target;
            if (row.TransactionCode == TransactionCode.Holding)
            {
                target = chains.LastOrDefault(chain =>
                    Continues(chain, row.SharesOwnedAfter)
                    && chain.Any(member => FootnoteKey(member) == key)
                    && !NamesAnotherBalance(row, chain[^1])
                );
            }
            else
            {
                var before = BalanceBefore(row);
                // A trade of no shares starts where it ends, so an equal balance proves nothing: under
                // another footnote it is another vehicle's (two trusts of one size, 0001339076-26-000024).
                var continued = chains
                    .Where(chain =>
                        Continues(chain, before)
                        && (row.Shares != 0 || chain.Exists(member => FootnoteKey(member) == key))
                    )
                    .ToList();
                target =
                    continued.LastOrDefault(chain =>
                        chain.Any(member => FootnoteKey(member) == key)
                    ) ?? continued.LastOrDefault();
                if (target == null)
                {
                    // A trade no balance continues joins its vehicle's newest balance, since a
                    // filer's jump is usually one vehicle's (footnoted plan purchases between
                    // trades). It is another vehicle when it opens a position from nothing, or
                    // when its balance footnotes share none with that balance's and a later trade
                    // still continues that balance (three trusts each given shares twice).
                    target = chains.LastOrDefault(chain =>
                        chain.Any(member => FootnoteKey(member) == key)
                    );
                    if (
                        target != null
                        && (
                            Opens(row)
                            || (
                                NamesAnotherBalance(row, target[^1])
                                && StillHeld(target[^1], rows.Skip(index + 1))
                            )
                        )
                    )
                        target = null;
                    guessed |= target != null;
                }
            }

            if (target == null)
            {
                target = [];
                chains.Add(target);
            }
            target.Add(row);
        }
        return chains;
    }

    // Both balances are footnoted, by different notes: the filer says which vehicle each one is.
    private static bool NamesAnotherBalance(InsiderTransaction holding, InsiderTransaction earlier)
    {
        var mine = holding.BalanceFootnoteIds ?? [];
        var theirs = earlier.BalanceFootnoteIds ?? [];
        return mine.Count > 0 && theirs.Count > 0 && !mine.Intersect(theirs).Any();
    }

    private static bool Continues(List<InsiderTransaction> chain, long balance) =>
        IsClose(chain[^1].SharesOwnedAfter, balance);

    // A later trade starts from this balance, so it lived on beside the trade that jumped from it.
    // A new balance note alone is no proof: filers footnote one vehicle's jumps (plan accruals,
    // reinvested dividends) and print one closing balance under each row's own note.
    private static bool StillHeld(
        InsiderTransaction balance,
        IEnumerable<InsiderTransaction> later
    ) =>
        later.Any(trade =>
            trade.TransactionCode != TransactionCode.Holding
            && IsClose(BalanceBefore(trade), balance.SharesOwnedAfter)
        );

    // The trade starts from no shares; a balance still holding some cannot be the one it opened.
    private static bool Opens(InsiderTransaction trade) =>
        Math.Abs(BalanceBefore(trade)) <= RoundingTolerance;

    internal static long BalanceBefore(InsiderTransaction row) =>
        row.AcquiredDisposed == AcquiredDisposed.Acquired
            ? row.SharesOwnedAfter - row.Shares
            : row.SharesOwnedAfter + row.Shares;

    private static bool IsUnnamed(InsiderTransaction row) =>
        string.IsNullOrEmpty(row.NatureOfOwnership)
        && (row.OwnershipNatureFootnoteIds == null || row.OwnershipNatureFootnoteIds.Count == 0);

    private const string PointerKey = "NOTE";

    // The notes a row cites for its holder, or the numbers in its text where it cites none.
    private static string FootnoteKey(InsiderTransaction row) =>
        row.OwnershipNatureFootnoteIds is { Count: > 0 } ids
            ? string.Join(',', ids.Order(StringComparer.Ordinal))
            : InsiderHolderNames.NoteMarks(row.NatureOfOwnership);

    // One balance: its rows in filing order, the row holding its closing balance, and its name.
    private sealed record Balance(
        List<InsiderTransaction> Rows,
        InsiderTransaction Closing,
        string Holding,
        bool FollowsForm = false
    );
}
