using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Models;

namespace Equibles.InsiderTrading.Repositories;

/// <summary>
/// Which filed balance closes a holding when an amendment's balance and a row it left standing in
/// the original disagree. Balances are never recomputed, so one of the filed ones has to be read.
/// </summary>
internal enum ContradictedBalance
{
    /// <summary>The row of the newest transaction day; on the same day the later filing's.</summary>
    NewestDayAsFiled,

    /// <summary>The last row the amendment left standing on the newest day, unless the amended one follows it.</summary>
    LastUnrestatedRow,

    /// <summary>Neither: the holding stays out until a later filing states it.</summary>
    Withheld,
}

/// <summary>
/// The balances an original ownership report and its amendments close together. Each filing's rows
/// are split on their own (<see cref="InsiderPositionBalances"/>), since footnote ids mean something
/// only inside one document, and an amendment's balances then answer for the same holdings: an
/// amendment that corrects one trade leaves every other holding of the original in place.
/// </summary>
internal static class InsiderFamilyBalances
{
    private const long RoundingTolerance = 1;

    public static InsiderPositionClosings Resolve(
        IReadOnlyCollection<InsiderTransaction> rows,
        ContradictedBalance contradicted = ContradictedBalance.NewestDayAsFiled
    )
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
                closings.Remove(original);
                if (ChooseBalance(original, row, contradicted) is { } closingRow)
                    closings.Add(closingRow);
            }
            earlier.AddRange(amendment);
        }
        return new InsiderPositionClosings(closings, ambiguous);
    }

    // The one place that decides between an amendment's balance and the original's for one holding.
    // The options differ only where the original's row is of a later or the same day; the recorded
    // cases that separate them are in InsiderFamilyBalancesTests.
    internal static InsiderTransaction ChooseBalance(
        InsiderTransaction original,
        InsiderTransaction amended,
        ContradictedBalance contradicted
    )
    {
        if (
            amended.TransactionDate > original.TransactionDate
            || original.SharesOwnedAfter == amended.SharesOwnedAfter
        )
            return amended;
        return contradicted switch
        {
            ContradictedBalance.NewestDayAsFiled => amended.TransactionDate
            == original.TransactionDate
                ? amended
                : original,
            ContradictedBalance.LastUnrestatedRow => StartsFrom(amended, original)
                ? amended
                : original,
            _ => StartsFrom(amended, original) ? amended : null,
        };
    }

    // The trade's own arithmetic says it began where the other row ended, on the same day or later.
    private static bool StartsFrom(InsiderTransaction trade, InsiderTransaction balance) =>
        trade.TransactionCode != TransactionCode.Holding
        && trade.TransactionDate >= balance.TransactionDate
        && trade.OwnershipNature == balance.OwnershipNature
        && Normalize(trade.NatureOfOwnership) == Normalize(balance.NatureOfOwnership)
        && IsClose(BalanceBefore(trade), balance.SharesOwnedAfter);

    private static bool IsSameHolding(InsiderTransaction first, InsiderTransaction second) =>
        first.OwnershipNature == second.OwnershipNature
        && Normalize(first.SecurityTitle) == Normalize(second.SecurityTitle)
        // A security held directly is one balance, whatever its rows add in the nature field.
        && (
            first.OwnershipNature == OwnershipNature.Direct
            || Normalize(first.NatureOfOwnership) == Normalize(second.NatureOfOwnership)
        );

    private static bool IsClose(long first, long second) =>
        Math.Abs(first - second) <= RoundingTolerance;

    private static long BalanceBefore(InsiderTransaction row) =>
        row.AcquiredDisposed == AcquiredDisposed.Acquired
            ? row.SharesOwnedAfter - row.Shares
            : row.SharesOwnedAfter + row.Shares;

    private static string Normalize(string text) =>
        string.Join(
                ' ',
                (text ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            )
            .ToUpperInvariant();
}
