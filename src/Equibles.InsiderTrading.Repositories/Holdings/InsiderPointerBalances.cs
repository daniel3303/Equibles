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
            var ordered = InsiderPositionBalances.InOrder(alike, asListed, ref undecided);
            var balances = InsiderPositionBalances
                .Chains(ordered)
                .SelectMany(SplitAtNothing)
                .SelectMany(part => SplitByHolder(part, holder))
                .Select(part => (Rows: part, Name: part.Select(holder).LastOrDefault(IsNamed)))
                .ToList();
            // A row that cites no note shares the one vehicle the others of its security name.
            var named = balances
                .Select(balance => balance.Name)
                .Where(IsVehicle)
                .Distinct()
                .Take(2)
                .ToList();
            foreach (var (balance, name) in balances)
                yield return new InsiderPointerBalance(
                    new InsiderPositionBalance(balance[^1], balance, asListed.Contains(balance[0])),
                    IsVehicle(name) ? name
                        : named is [var only] && !balance.Exists(row => notes(row).Count > 0) ? only
                        : null,
                    MayContinue(balance, name, balances, ordered)
                );
        }
    }

    private static bool IsNamed(string holder) => holder != null;

    // A holder proven among the reporting persons is given by its CIK.
    private static bool IsVehicle(string holder) => holder?.StartsWith('=') == false;

    // Two named vehicles are two balances however their amounts meet. Where a trade of one starts from
    // the closing of exactly one other, the filer may have cited the wrong note and the earlier balance
    // be gone: a doubt, never proof (0000950170-25-111529).
    private static InsiderTransaction MayContinue(
        List<InsiderTransaction> rows,
        string name,
        List<(List<InsiderTransaction> Rows, string Name)> balances,
        List<InsiderTransaction> ordered
    )
    {
        var first = rows[0];
        var opening = InsiderPositionBalances.BalanceBefore(first);
        if (
            name == null
            || first.TransactionCode == TransactionCode.Holding
            || first.Shares <= 0
            || opening <= 0
        )
            return null;
        var earlier = balances
            .Where(other =>
                other.Name != null
                && other.Name != name
                && other.Rows[^1].SharesOwnedAfter > 0
                && InsiderHoldings.Agrees(other.Rows[^1].SharesOwnedAfter, opening)
                && ordered.IndexOf(other.Rows[^1]) < ordered.IndexOf(first)
            )
            .Take(2)
            .ToList();
        return earlier is [var only] ? only.Rows[^1] : null;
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
        var current = named.Select(row => row.Holder).FirstOrDefault(IsNamed);
        return named
            .GroupBy(row => current = row.Holder ?? current)
            .Select(part => part.Select(row => row.Row).ToList());
    }
}

/// <summary>A balance of footnote-only rows and the holder its rows' notes prove or name.</summary>
/// <param name="Holder">Null when the notes name nobody exactly.</param>
/// <param name="MayContinue">
/// The closing row of the one other named vehicle whose balance its first trade starts from; else null.
/// </param>
internal sealed record InsiderPointerBalance(
    InsiderPositionBalance Balance,
    string Holder,
    InsiderTransaction MayContinue = null
);
