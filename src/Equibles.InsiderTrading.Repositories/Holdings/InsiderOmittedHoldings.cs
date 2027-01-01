using Equibles.CorporateActions.Data.Models;
using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Each person's newest word on each vehicle. A newer filing that leaves a vehicle out does not end
/// it: the last balance stays unless the person's own later rows continue it. What only might
/// continue it stays counted, with the shares in doubt marked.
/// </summary>
internal static class InsiderOmittedHoldings
{
    public static IEnumerable<InsiderHoldingBalance> Current(
        List<InsiderHoldingBalance> balances,
        List<StockSplit> splits
    )
    {
        var persons = balances.ToLookup(balance => balance.Owner);
        return persons.SelectMany(person => Current(person.ToList(), balances, persons, splits));
    }

    private static IEnumerable<InsiderHoldingBalance> Current(
        List<InsiderHoldingBalance> reports,
        List<InsiderHoldingBalance> everyone,
        ILookup<string, InsiderHoldingBalance> persons,
        List<StockSplit> splits
    )
    {
        var newest = reports.Max(balance => balance.Filing);
        var gainsUsed = new Dictionary<string, long>();
        var lanes = reports
            .GroupBy(balance => balance.Lane)
            .OrderByDescending(lane => lane.Max(balance => balance.Filing))
            .ThenBy(lane => lane.Key.ShareClass, StringComparer.Ordinal)
            .ThenByDescending(lane => lane.Key.IsDirect)
            .ThenBy(lane => lane.Key.Vehicle, StringComparer.Ordinal);
        foreach (var lane in lanes)
        {
            var stated = lane.Max(balance => balance.Filing);
            var closing = lane.Where(balance => balance.Filing == stated).ToList();
            // A lane closed at nothing still says its block is gone.
            if (stated != newest && closing.Sum(balance => balance.Shares) > 0)
            {
                var others = reports
                    .Where(balance =>
                        balance.ShareClass == lane.Key.ShareClass && balance.Lane != lane.Key
                    )
                    .ToList();
                if (IsTradedOn(closing, stated, others, splits))
                    continue;
                closing = closing
                    .Where(balance => !IsStillReported(balance, reports, stated))
                    .ToList();
                MarkGains(closing, stated, others, gainsUsed, splits);
                foreach (
                    var balance in closing.Where(balance =>
                        IsReciprocal(balance, reports, everyone, persons)
                    )
                )
                    balance.SharesInDoubt = balance.Shares;
            }
            foreach (var balance in closing)
                yield return balance;
        }
    }

    // A trade of the person's, in the same filing or later, starts from exactly this balance.
    private static bool IsTradedOn(
        List<InsiderHoldingBalance> omitted,
        int stated,
        List<InsiderHoldingBalance> others,
        List<StockSplit> splits
    )
    {
        var amounts = omitted
            .Where(balance => balance.Shares > 0)
            .Select(balance => balance.Shares)
            .Append(omitted.Sum(balance => balance.Shares))
            .ToList();
        return others
            .Where(balance => balance.Filing >= stated)
            .SelectMany(balance => balance.Rows)
            .Where(row => row.TransactionCode != TransactionCode.Holding)
            .Select(row =>
                InsiderHoldings.Adjusted(InsiderPositionBalances.BalanceBefore(row), row, splits)
            )
            .Any(before => amounts.Any(amount => InsiderHoldings.Agrees(amount, before)));
    }

    // The person still reports as many balances of this size as when the vehicle was last named, so
    // it goes on under another label.
    private static bool IsStillReported(
        InsiderHoldingBalance omitted,
        List<InsiderHoldingBalance> reports,
        int stated
    )
    {
        if (omitted.Shares <= 0)
            return false;
        var alike = reports
            .Where(balance =>
                balance.Filing >= stated
                && balance.ShareClass == omitted.ShareClass
                && InsiderHoldings.Agrees(balance.Shares, omitted.Shares)
            )
            .ToLookup(balance => balance.Filing);
        var then = alike[stated].Count();
        return alike.Any(filing => filing.Key > stated && filing.Count() >= then);
    }

    // Shares the person's other vehicles gained since, other than by buying or by award, may be
    // these under another name. At most the gain is in doubt, and each gain only once.
    private static void MarkGains(
        List<InsiderHoldingBalance> omitted,
        int stated,
        List<InsiderHoldingBalance> others,
        Dictionary<string, long> used,
        List<StockSplit> splits
    )
    {
        if (omitted.Count == 0)
            return;
        var shareClass = omitted[0].ShareClass;
        var gained = others
            .GroupBy(balance => balance.Lane)
            .Sum(lane => UnexplainedGain(lane, stated, splits));
        var doubt = Math.Clamp(
            gained - used.GetValueOrDefault(shareClass),
            0,
            omitted.Sum(balance => balance.Shares)
        );
        used[shareClass] = used.GetValueOrDefault(shareClass) + doubt;
        foreach (var balance in omitted.OrderBy(balance => balance.Closing.TransactionOrder))
        {
            balance.SharesInDoubt = Math.Min(balance.Shares, doubt);
            doubt -= balance.SharesInDoubt;
        }
    }

    private static long UnexplainedGain(
        IEnumerable<InsiderHoldingBalance> lane,
        int stated,
        List<StockSplit> splits
    )
    {
        long known = 0;
        long gained = 0;
        foreach (var filing in lane.GroupBy(balance => balance.Filing).OrderBy(f => f.Key))
        {
            var closing = filing.Sum(balance => balance.Shares);
            var earned = filing
                .SelectMany(balance => balance.Rows)
                .Where(IsEarned)
                .Sum(row => InsiderHoldings.Adjusted(row.Shares, row, splits));
            if (filing.Key > stated)
                gained += Math.Max(0, closing - known - earned);
            known = closing;
        }
        return gained;
    }

    private static bool IsEarned(InsiderTransaction row) =>
        row.AcquiredDisposed == AcquiredDisposed.Acquired
        && row.TransactionCode
            is TransactionCode.Purchase
                or TransactionCode.Award
                or TransactionCode.Conversion
                or TransactionCode.Exercise;

    // "By Spouse", from a person whose spouse reported both balances the other way round: the
    // spouse's own reports may be what holds these shares now.
    private static bool IsReciprocal(
        InsiderHoldingBalance omitted,
        List<InsiderHoldingBalance> reports,
        List<InsiderHoldingBalance> everyone,
        ILookup<string, InsiderHoldingBalance> persons
    ) =>
        !omitted.IsDirect
        && omitted.Holder == null
        && omitted.Shares > 0
        && everyone
            .Where(other =>
                other.Owner != omitted.Owner
                && other.IsDirect
                && other.ShareClass == omitted.ShareClass
                && InsiderHoldings.Agrees(other.Shares, omitted.Shares)
            )
            .Select(other => other.Owner)
            .Distinct()
            .Any(other =>
                persons[other]
                    .Any(theirs =>
                        !theirs.IsDirect
                        && theirs.Shares > 0
                        && reports.Any(mine =>
                            mine.IsDirect
                            && mine.Shares > 0
                            && InsiderHoldings.Agrees(mine.Shares, theirs.Shares)
                        )
                    )
            );
}
