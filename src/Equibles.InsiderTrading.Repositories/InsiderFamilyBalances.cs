using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings;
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
        var filings = InFilingOrder(
            rows.GroupBy(row => row.AccessionNumber).Select(filing => filing.ToList())
        );
        if (filings.Count < 2)
            return InsiderPositionBalances.Resolve(rows);
        var resolved = filings.Select(filing => InsiderPositionBalances.Resolve(filing)).ToList();
        var closings = Combine(
            resolved.Select((filing, index) => (filing.Rows, filings[index])).ToList()
        );
        return closings with
        {
            IndirectAmbiguous =
                closings.IndirectAmbiguous || resolved.Any(filing => filing.IndirectAmbiguous),
            UndecidedOrders = resolved.Sum(filing => filing.UndecidedOrders),
        };
    }

    /// <summary>The original first, then its amendments as they were filed.</summary>
    public static List<List<InsiderTransaction>> InFilingOrder(
        IEnumerable<List<InsiderTransaction>> filings
    ) =>
        filings
            .OrderBy(filing => filing[0].IsAmendment)
            .ThenBy(filing => filing.Min(row => row.FilingDate))
            .ThenBy(filing => filing[0].AccessionNumber, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The closing rows that count among those the filings of one family close at, given in
    /// <see cref="InFilingOrder"/> each with all of its rows.
    /// </summary>
    /// <param name="areApart">
    /// Whether two closings are known to be different holdings although they read alike: their
    /// footnotes name two vehicles. Null where the notes were not read.
    /// </param>
    public static InsiderPositionClosings Combine(
        IReadOnlyList<(List<InsiderTransaction> Closings, List<InsiderTransaction> Rows)> filings,
        Func<InsiderTransaction, InsiderTransaction, bool> areApart = null
    )
    {
        var ambiguous = false;
        var closings = new List<InsiderTransaction>(filings[0].Closings);
        var earlier = new List<InsiderTransaction>(filings[0].Rows);
        var inDoubt = new Dictionary<Guid, long>();
        foreach (var amendment in filings.Skip(1))
        {
            var open = new List<InsiderTransaction>(closings);
            foreach (var row in amendment.Closings)
            {
                // A row of the same holding left standing starts from the amended balance, so that one
                // was passed on the way.
                if (earlier.Any(later => StartsFrom(later, row)))
                    continue;
                var candidates = open.Where(closing =>
                        IsSameHolding(closing, row)
                        // An equal or continued balance is one holding under a corrected name.
                        && (
                            IsClose(closing.SharesOwnedAfter, row.SharesOwnedAfter)
                            || StartsFrom(row, closing)
                            || areApart?.Invoke(closing, row) != true
                        )
                    )
                    .ToList();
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
            earlier.AddRange(amendment.Rows);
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
        && IsSameHolding(trade, balance)
        && IsClose(InsiderPositionBalances.BalanceBefore(trade), balance.SharesOwnedAfter);

    private static bool IsSameHolding(InsiderTransaction first, InsiderTransaction second) =>
        first.OwnershipNature == second.OwnershipNature
        && IsSameSecurity(first.SecurityTitle, second.SecurityTitle)
        // A security held directly is one balance, whatever its rows add in the nature field.
        && (first.OwnershipNature == OwnershipNature.Direct || Holder(first) == Holder(second));

    // "Common Stock" on one row is the "Common Stock, par value $0.01 per share" of the next, but a
    // class is a security of its own.
    private static bool IsSameSecurity(string first, string second) =>
        InsiderHolderNames.Words(first) == InsiderHolderNames.Words(second)
        || (
            InsiderShareTitles.IsCommon(first)
            && InsiderShareTitles.IsCommon(second)
            && InsiderShareTitles.Designation(first) == InsiderShareTitles.Designation(second)
        );

    private static bool IsClose(long first, long second) =>
        Math.Abs(first - second) <= RoundingTolerance;

    private static string Holder(InsiderTransaction row) =>
        InsiderHolderNames.Holder(row.NatureOfOwnership);
}
