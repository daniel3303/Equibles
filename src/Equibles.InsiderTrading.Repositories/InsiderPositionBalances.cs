using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Models;

namespace Equibles.InsiderTrading.Repositories;

/// <summary>
/// Splits one filing's rows into the balances it reports. Direct holdings of a security are one
/// balance. Indirect rows are grouped by their filed nature of ownership, and within a group a row
/// continues the balance its trade started from (shares owned after, less the shares acquired or
/// plus those disposed); a holding row is a separate balance unless it repeats one. Footnote ids
/// only break ties: filers attach one-off footnotes to single trades of one vehicle. A holding
/// line whose balance footnotes share nothing with the footnotes on the balance it equals names
/// another vehicle; trades never split on balance footnotes, which often explain a jump instead.
/// </summary>
public static class InsiderPositionBalances
{
    // Fractional share counts are rounded on their own, so a continued balance may be off by one.
    private const long RoundingTolerance = 1;

    public static InsiderPositionClosings Resolve(IEnumerable<InsiderTransaction> rows)
    {
        var (balances, ambiguous) = Split(rows);
        return new InsiderPositionClosings(
            balances.Select(balance => balance.Closing).ToList(),
            ambiguous
        );
    }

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

    private static (List<Balance> Balances, bool Ambiguous) Split(
        IEnumerable<InsiderTransaction> rows
    )
    {
        var balances = new List<Balance>();
        var ambiguous = false;
        foreach (
            var security in rows.GroupBy(t => (Title: t.SecurityTitle ?? "", t.OwnershipNature))
        )
        {
            if (security.Key.OwnershipNature == OwnershipNature.Direct)
            {
                balances.Add(
                    new Balance(
                        [.. security],
                        security.AsQueryable().OrderCurrentPositionFirst().First(),
                        null
                    )
                );
                continue;
            }

            foreach (
                var vehicle in security.GroupBy(t =>
                    (Unnamed: IsUnnamed(t), Nature: (t.NatureOfOwnership ?? "").ToUpperInvariant())
                )
            )
            {
                var ordered = vehicle.OrderBy(t => t.TransactionOrder).ThenBy(t => t.Id).ToList();
                var chains = Chain(ordered, out var guessed);
                if (vehicle.Key.Unnamed)
                {
                    // Rows parsed before vehicles were recorded keep one balance, the newest.
                    balances.Add(
                        new Balance(
                            ordered,
                            vehicle.AsQueryable().OrderCurrentPositionFirst().First(),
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
                                Name(ordered[0].NatureOfOwnership, chains, index, alike)
                            )
                    )
                );
                ambiguous |= guessed || alike;
            }
        }

        return (balances, ambiguous);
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

    // Each chain is one vehicle's rows in filing order; its last row holds the closing balance.
    private static List<List<InsiderTransaction>> Chain(
        List<InsiderTransaction> rows,
        out bool guessed
    )
    {
        guessed = false;
        var chains = new List<List<InsiderTransaction>>();
        foreach (var row in rows)
        {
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
                var continued = chains.Where(chain => Continues(chain, before)).ToList();
                target =
                    continued.LastOrDefault(chain =>
                        chain.Any(member => FootnoteKey(member) == key)
                    ) ?? continued.LastOrDefault();
                if (target == null)
                {
                    target = chains.LastOrDefault(chain =>
                        chain.Any(member => FootnoteKey(member) == key)
                    );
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
        Math.Abs(chain[^1].SharesOwnedAfter - balance) <= RoundingTolerance;

    private static long BalanceBefore(InsiderTransaction row) =>
        row.AcquiredDisposed == AcquiredDisposed.Acquired
            ? row.SharesOwnedAfter - row.Shares
            : row.SharesOwnedAfter + row.Shares;

    private static bool IsUnnamed(InsiderTransaction row) =>
        string.IsNullOrEmpty(row.NatureOfOwnership)
        && (row.OwnershipNatureFootnoteIds == null || row.OwnershipNatureFootnoteIds.Count == 0);

    private static string FootnoteKey(InsiderTransaction row) =>
        string.Join(',', (row.OwnershipNatureFootnoteIds ?? []).Order(StringComparer.Ordinal));

    // One balance: its rows in filing order, the row holding its closing balance, and its name.
    private sealed record Balance(
        List<InsiderTransaction> Rows,
        InsiderTransaction Closing,
        string Holding
    );
}
