using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Models;

namespace Equibles.InsiderTrading.Repositories;

/// <summary>
/// The balances an original ownership report and its amendments close together. Each filing's rows
/// are split on their own (<see cref="InsiderPositionBalances"/>), since footnote ids mean something
/// only inside one document, and an amendment's balances then answer for the same holdings: an
/// amendment that corrects one trade leaves every other holding of the original in place.
/// </summary>
internal static class InsiderFamilyBalances
{
    private const long RoundingTolerance = 1;

    public static InsiderPositionClosings Resolve(IReadOnlyCollection<InsiderTransaction> rows)
    {
        var filings = rows.GroupBy(row => row.AccessionNumber)
            .Select(filing => filing.ToList())
            .OrderBy(filing => filing[0].IsAmendment)
            .ThenBy(filing => filing.Min(row => row.FilingDate))
            .ThenBy(filing => filing[0].AccessionNumber, StringComparer.Ordinal)
            .ToList();
        if (filings.Count < 2)
            return InsiderPositionBalances.Resolve(rows);

        var first = InsiderPositionBalances.Resolve(filings[0]);
        var ambiguous = first.IndirectAmbiguous;
        var closings = first.Rows;
        var earlier = new List<InsiderTransaction>(filings[0]);
        var inDoubt = new Dictionary<Guid, long>();
        foreach (var amendment in filings.Skip(1))
        {
            var amended = InsiderPositionBalances.Resolve(amendment);
            ambiguous |= amended.IndirectAmbiguous;
            var open = new List<InsiderTransaction>(closings);
            foreach (var row in amended.Rows)
            {
                // A row left standing starts from the amended balance, so that one was passed on the
                // way, whatever title the filer gave the security in each row.
                if (earlier.Any(later => StartsFrom(later, row)))
                    continue;
                var candidates = open.Where(closing => IsSameHolding(closing, row)).ToList();
                if (candidates.Count > 1)
                {
                    // Several holdings read alike: only one connected by its balance can be meant.
                    var connected = candidates
                        .Where(closing =>
                            IsClose(closing.SharesOwnedAfter, row.SharesOwnedAfter)
                            || StartsFrom(row, closing)
                        )
                        .ToList();
                    if (connected.Count != 1)
                    {
                        ambiguous = true;
                        continue;
                    }
                    candidates = connected;
                }
                if (candidates.Count == 0)
                {
                    closings.Add(row);
                    continue;
                }
                var original = candidates[0];
                open.Remove(original);
                if (AmendmentCloses(original, row))
                {
                    closings.Remove(original);
                    closings.Add(row);
                    inDoubt.Remove(original.Id);
                }
                else
                {
                    inDoubt[original.Id] = Math.Max(
                        inDoubt.GetValueOrDefault(original.Id),
                        Math.Abs(original.SharesOwnedAfter - row.SharesOwnedAfter)
                    );
                }
            }
            earlier.AddRange(amendment);
        }
        return new InsiderPositionClosings(closings, ambiguous) { InDoubt = inDoubt };
    }

    // Decides between an amendment's filed balance and the original's for one holding. The last row of
    // the newest day the amendment left standing counts, and the amendment's balance only where no
    // later such row exists: when it is of a later day, when its trade starts from that row, or when it
    // is a holding line, which states the position after every trade its report covers. A row left
    // standing keeps the difference beside it as shares in doubt.
    internal static bool AmendmentCloses(InsiderTransaction original, InsiderTransaction amended) =>
        original.SharesOwnedAfter == amended.SharesOwnedAfter
        || amended.TransactionDate > original.TransactionDate
        || amended.TransactionCode == TransactionCode.Holding
        || StartsFrom(amended, original);

    // The trade's own arithmetic says it began where the other row ended, on the same day or later.
    private static bool StartsFrom(InsiderTransaction trade, InsiderTransaction balance) =>
        trade.TransactionCode != TransactionCode.Holding
        && trade.TransactionDate >= balance.TransactionDate
        && trade.OwnershipNature == balance.OwnershipNature
        && Holder(trade) == Holder(balance)
        && IsClose(BalanceBefore(trade), balance.SharesOwnedAfter);

    private static bool IsSameHolding(InsiderTransaction first, InsiderTransaction second) =>
        first.OwnershipNature == second.OwnershipNature
        && Normalize(first.SecurityTitle) == Normalize(second.SecurityTitle)
        // A security held directly is one balance, whatever its rows add in the nature field.
        && (first.OwnershipNature == OwnershipNature.Direct || Holder(first) == Holder(second));

    private static bool IsClose(long first, long second) =>
        Math.Abs(first - second) <= RoundingTolerance;

    private static long BalanceBefore(InsiderTransaction row) =>
        row.AcquiredDisposed == AcquiredDisposed.Acquired
            ? row.SharesOwnedAfter - row.Shares
            : row.SharesOwnedAfter + row.Shares;

    private static string Holder(InsiderTransaction row) =>
        InsiderOwnershipNature.Normalize(row.NatureOfOwnership);

    private static string Normalize(string text) =>
        string.Join(
                ' ',
                (text ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            )
            .ToUpperInvariant();
}
