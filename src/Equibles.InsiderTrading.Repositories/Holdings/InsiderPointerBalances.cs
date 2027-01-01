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
    public static IEnumerable<InsiderPointerBalance> Resolve(
        IEnumerable<InsiderTransaction> rows,
        Func<InsiderTransaction, List<string>> notes,
        Func<InsiderTransaction, string> holder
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
                .SelectMany(part => SplitByHolder(part, holder))
                .Select(part =>
                    (
                        Rows: part,
                        Holder: part.Select(holder)
                            .LastOrDefault(name => name?.StartsWith('=') == false)
                    )
                )
                .ToList();
            // A row that cites no note shares the one vehicle the others of its security name.
            var named = balances
                .Select(balance => balance.Holder)
                .Where(name => name != null)
                .Distinct()
                .Take(2)
                .ToList();
            foreach (var (balance, name) in balances)
                yield return new InsiderPointerBalance(
                    new InsiderPositionBalance(balance[^1], balance, asListed.Contains(balance[0])),
                    name == null
                    && named is [var only]
                    && !balance.Exists(row => notes(row).Count > 0)
                        ? only
                        : name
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

    // A row that names nobody stays with the vehicle named before it.
    private static IEnumerable<List<InsiderTransaction>> SplitByHolder(
        List<InsiderTransaction> rows,
        Func<InsiderTransaction, string> holder
    )
    {
        var named = rows.Select(row => (Row: row, Holder: holder(row))).ToList();
        var current = named.Select(row => row.Holder).FirstOrDefault(name => name != null);
        return named
            .GroupBy(row => current = row.Holder ?? current)
            .Select(part => part.Select(row => row.Row).ToList());
    }
}

/// <summary>A balance of footnote-only rows and the holder its rows' notes prove or name.</summary>
/// <param name="Holder">Null when the notes name nobody exactly.</param>
internal sealed record InsiderPointerBalance(InsiderPositionBalance Balance, string Holder);
