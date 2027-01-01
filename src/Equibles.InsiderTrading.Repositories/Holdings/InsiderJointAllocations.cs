using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Splits a joint filing's direct rows by the signer who holds them, before any trade is followed:
/// one table lists the shares of several persons, each row a holding of its own. Read as one
/// person's, all but the last would be taken for earlier states of one balance.
/// </summary>
internal static class InsiderJointAllocations
{
    private const long RoundingTolerance = 1;

    public static List<InsiderPositionBalance> Split(
        IEnumerable<InsiderTransaction> rows,
        IReadOnlyDictionary<string, string> notes
    ) =>
        rows.GroupBy(row => InsiderHolderNames.Words(row.SecurityTitle))
            .SelectMany(security =>
                SplitSecurity(security.OrderBy(row => row.TransactionOrder).ToList(), notes)
            )
            .ToList();

    private static IEnumerable<InsiderPositionBalance> SplitSecurity(
        List<InsiderTransaction> rows,
        IReadOnlyDictionary<string, string> notes
    )
    {
        var wordings = rows.Select(row => Wordings(row, notes)).ToList();
        // What every row's notes say sets none of them apart.
        var shared = wordings
            .Skip(1)
            .Aggregate(
                wordings[0].ToHashSet(),
                (common, wording) =>
                {
                    common.IntersectWith(wording);
                    return common;
                }
            );
        var allocations = new List<Allocation>();
        foreach (var (row, wording) in rows.Zip(wordings))
        {
            wording.ExceptWith(shared);
            var allocation = Continued(row, wording, allocations);
            if (allocation == null)
                allocations.Add(allocation = new Allocation([], []));
            allocation.Rows.Add(row);
            allocation.Wording.UnionWith(wording);
        }
        return allocations.Select(allocation => new InsiderPositionBalance(
            allocation.Rows[^1],
            allocation.Rows
        ));
    }

    // A holding line is always a balance of its own. A trade continues the allocation it starts
    // from, else the newest one, since a filer's jump is usually one holder's; never one whose notes
    // word another holder.
    private static Allocation Continued(
        InsiderTransaction row,
        HashSet<string> wording,
        List<Allocation> allocations
    )
    {
        if (row.TransactionCode == TransactionCode.Holding)
            return null;
        var before = InsiderPositionBalances.BalanceBefore(row);
        var candidates = allocations
            .Where(allocation =>
                wording.Count == 0
                || allocation.Wording.Count == 0
                || allocation.Wording.Overlaps(wording)
            )
            .ToList();
        var startedFrom = candidates.LastOrDefault(allocation =>
            Math.Abs(allocation.Rows[^1].SharesOwnedAfter - before) <= RoundingTolerance
        );
        var opens = Math.Abs(before) <= RoundingTolerance;
        return startedFrom ?? (opens ? null : candidates.LastOrDefault());
    }

    private static HashSet<string> Wordings(
        InsiderTransaction row,
        IReadOnlyDictionary<string, string> notes
    ) =>
        notes == null
            ? []
            : (row.OwnershipNatureFootnoteIds ?? [])
                .Concat(row.BalanceFootnoteIds ?? [])
                .Where(notes.ContainsKey)
                .SelectMany(id => InsiderHoldingNotes.HolderWordings(notes[id]))
                .ToHashSet();

    private sealed record Allocation(List<InsiderTransaction> Rows, HashSet<string> Wording);
}
