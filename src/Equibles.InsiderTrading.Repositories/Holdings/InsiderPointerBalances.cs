using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Splits one filing's rows whose nature of ownership only points at the footnotes ("See footnote")
/// into the balances they report.
/// <para>
/// Rows run on by their balance. Rows that met by amount alone part again where their own notes name
/// different vehicles, or where one balance was sold out and the next opens from nothing.
/// </para>
/// </summary>
internal static class InsiderPointerBalances
{
    /// <param name="rows">The filing's footnote-only rows.</param>
    /// <param name="notes">The notes bound to a row.</param>
    /// <param name="holder">The holder a row's own notes prove or name, or null.</param>
    /// <param name="heldDirectly">
    /// Whether the filing states such a holder's shares of the row's security in direct rows.
    /// </param>
    public static IEnumerable<InsiderPointerBalance> Resolve(
        IEnumerable<InsiderTransaction> rows,
        Func<InsiderTransaction, List<string>> notes,
        Func<InsiderTransaction, string> holder,
        Func<InsiderTransaction, string, bool> heldDirectly
    )
    {
        // Grouped and ordered as InsiderPositionBalances does, so both readers close alike.
        foreach (
            var alike in rows.GroupBy(row =>
                (
                    InsiderHolderNames.Words(row.SecurityTitle),
                    InsiderPositionBalances.HolderKey(row, severalFilings: false)
                )
            )
        )
        {
            var asListed = new HashSet<InsiderTransaction>();
            // Counted with the filing's other rows (InsiderPositionBalances.UndecidedOrders).
            var undecided = 0;
            var balances = InsiderPositionBalances
                .Chains(InsiderPositionBalances.InOrder(alike, asListed, ref undecided))
                .SelectMany(SplitAtNothing)
                .SelectMany(part => SplitByHolder(part, holder, heldDirectly))
                .ToList();
            // A row that cites no note shares the one vehicle the others of its security name.
            var named = balances
                .Select(balance => balance.Holder)
                .Where(name => name != null)
                .Distinct()
                .Take(2)
                .ToList();
            foreach (var (balance, name, notedBy) in balances)
                yield return new InsiderPointerBalance(
                    new InsiderPositionBalance(balance[^1], balance, asListed.Contains(balance[0])),
                    name == null
                    && named is [var only]
                    && !balance.Exists(row => notes(row).Count > 0)
                        ? only
                        : name,
                    notedBy
                );
        }
    }

    // A balance sold out does not go on in a block that opens from nothing.
    private static IEnumerable<List<InsiderTransaction>> SplitAtNothing(
        List<InsiderTransaction> rows
    )
    {
        var part = new List<InsiderTransaction> { rows[0] };
        foreach (var (earlier, row) in rows.Zip(rows.Skip(1)))
        {
            var opensAnew =
                row.TransactionCode == TransactionCode.Holding
                    ? row.SharesOwnedAfter > 0
                    : InsiderPositionBalances.BalanceBefore(row) <= 0;
            if (earlier.SharesOwnedAfter <= 0 && opensAnew)
            {
                yield return part;
                part = [];
            }
            part.Add(row);
        }
        yield return part;
    }

    // A row that names nobody stays with the vehicle named before it. Two named vehicles are two
    // balances however their amounts meet, with one exception: the filing states the second one's
    // shares in direct rows under that note, and this indirect trade starts exactly where the first
    // one's balance ended. Then the filer cited the wrong note (0000950170-25-111529: a second fund's
    // sales under the note of the fund that holds directly).
    private static IEnumerable<(
        List<InsiderTransaction> Rows,
        string Holder,
        InsiderTransaction NotedBy
    )> SplitByHolder(
        List<InsiderTransaction> rows,
        Func<InsiderTransaction, string> holder,
        Func<InsiderTransaction, string, bool> heldDirectly
    )
    {
        var named = rows.Select(row => (Row: row, Name: holder(row))).ToList();
        var current = named.Select(row => row.Name).FirstOrDefault(name => name != null);
        var held = new List<(InsiderTransaction Row, string Name, string Holder)>();
        foreach (var (row, name) in named)
        {
            var isMistaken =
                name != null
                && name != current
                && held.Count > 0
                && RunsOn(held[^1].Row, row)
                && heldDirectly(row, name);
            if (!isMistaken)
                current = name ?? current;
            held.Add((row, name, current));
        }
        foreach (var part in held.GroupBy(row => row.Holder))
        {
            var closing = part.Last();
            yield return (
                part.Select(row => row.Row).ToList(),
                part.Key?.StartsWith('=') == false ? part.Key : null,
                closing.Name == null || closing.Name == part.Key
                    ? null
                    : part.Last(row => row.Name == part.Key).Row
            );
        }
    }

    private static bool RunsOn(InsiderTransaction earlier, InsiderTransaction trade) =>
        trade.TransactionCode != TransactionCode.Holding
        && trade.Shares > 0
        && earlier.SharesOwnedAfter > 0
        && InsiderHoldings.Agrees(
            InsiderPositionBalances.BalanceBefore(trade),
            earlier.SharesOwnedAfter
        );
}

/// <summary>A balance of footnote-only rows and the holder its rows' notes prove or name.</summary>
/// <param name="Holder">Null when the notes name nobody exactly.</param>
/// <param name="NotedBy">
/// The row whose notes say who holds the balance, where its closing row cites a wrong one; else null.
/// </param>
internal sealed record InsiderPointerBalance(
    InsiderPositionBalance Balance,
    string Holder,
    InsiderTransaction NotedBy = null
);
