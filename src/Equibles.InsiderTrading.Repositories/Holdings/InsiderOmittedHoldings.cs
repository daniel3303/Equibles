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
            .ThenBy(lane => lane.Key.Vehicle, StringComparer.Ordinal)
            .Select(lane => (lane.Key, Closing: Newest(lane)))
            .ToList();
        var later = new InsiderReplacedVehicles(reports);
        // A lane closed at nothing still says its block is gone.
        var goingOn = lanes
            .Where(lane =>
                lane.Closing[0].Filing != newest && lane.Closing.Sum(balance => balance.Shares) > 0
            )
            .ToDictionary(lane => lane.Key, lane => later.GoOn(lane.Key, lane.Closing));
        // Before any other lane: the rise these shares explain may be no other balance's.
        var open = lanes
            .Where(lane =>
                goingOn.TryGetValue(lane.Key, out var on) && on.Replaced.Count < lane.Closing.Count
            )
            .ToList();
        var takenOver = later.TakenOver(open).ToHashSet();
        var accountedFor = open.Where(lane =>
                goingOn[lane.Key].Replaced.Count == 0
                && (takenOver.Contains(lane.Key) || later.AreAccountedFor(lane.Key, lane.Closing))
            )
            .ToDictionary(lane => lane.Key, lane => lane.Closing.Sum(balance => balance.Shares));
        foreach (var (lane, shares) in accountedFor)
            gainsUsed[lane.ShareClass] = gainsUsed.GetValueOrDefault(lane.ShareClass) + shares;
        foreach (var (lane, newestClosing) in lanes)
        {
            var closing = newestClosing;
            if (goingOn.TryGetValue(lane, out var on))
            {
                closing = closing.FindAll(balance => !on.Replaced.Contains(balance));
                if (closing.Count == 0 || accountedFor.ContainsKey(lane))
                    continue;
                var stated = closing[0].Filing;
                var others = reports.Where(balance => balance.Lane != lane).ToList();
                if (IsTradedOn(closing, stated, others, splits))
                    continue;
                closing = closing.FindAll(balance => !IsStillReported(balance, reports, stated));
                MarkGains(closing, stated, others, gainsUsed, splits);
                foreach (
                    var balance in closing.Where(balance =>
                        on.IsInDoubt || IsReciprocal(balance, reports, everyone, persons)
                    )
                )
                    balance.SharesInDoubt = balance.Shares;
            }
            foreach (var balance in closing)
                yield return balance;
        }
    }

    private static List<InsiderHoldingBalance> Newest(
        IGrouping<InsiderHoldingLane, InsiderHoldingBalance> lane
    )
    {
        var stated = lane.Max(balance => balance.Filing);
        return lane.Where(balance => balance.Filing == stated).ToList();
    }

    // A trade of the person's starts from exactly this balance, or a later row receives exactly it
    // from elsewhere: a transfer, or a conversion into another class.
    private static bool IsTradedOn(
        List<InsiderHoldingBalance> omitted,
        int stated,
        List<InsiderHoldingBalance> others,
        List<StockSplit> splits
    )
    {
        var shareClass = omitted[0].ShareClass;
        var amounts = omitted
            .Where(balance => balance.Shares > 0)
            .Select(balance => balance.Shares)
            .Append(omitted.Sum(balance => balance.Shares))
            .ToList();
        bool Matches(long shares, InsiderTransaction row) =>
            amounts.Any(amount =>
                InsiderHoldings.Agrees(amount, InsiderHoldings.Adjusted(shares, row, splits))
            );

        return others
            .Where(balance => balance.Filing >= stated)
            .Any(balance =>
                balance.Rows.Any(row =>
                    (
                        balance.ShareClass == shareClass
                        && row.TransactionCode != TransactionCode.Holding
                        && Matches(InsiderPositionBalances.BalanceBefore(row), row)
                    )
                    || (
                        balance.Filing > stated
                        && IsReceived(row, balance.ShareClass != shareClass)
                        && Matches(row.Shares, row)
                    )
                )
            );
    }

    private static bool IsReceived(InsiderTransaction row, bool fromAnotherClass) =>
        row.AcquiredDisposed == AcquiredDisposed.Acquired
        && row.TransactionCode switch
        {
            TransactionCode.Gift
            or TransactionCode.Inheritance
            or TransactionCode.Discretionary
            or TransactionCode.Other => true,
            TransactionCode.Conversion or TransactionCode.Exercise => fromAnotherClass,
            _ => false,
        };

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
            .Sum(lane => UnexplainedGain(lane, stated, lane.Key.ShareClass != shareClass, splits));
        var doubt = Math.Clamp(
            gained - used.GetValueOrDefault(shareClass),
            0,
            omitted.Sum(balance => balance.Shares)
        );
        used[shareClass] = used.GetValueOrDefault(shareClass) + doubt;
        foreach (var balance in omitted.OrderBy(balance => balance.Closing.TransactionOrder))
        {
            var gainedElsewhere = Math.Min(balance.Shares, doubt);
            // An amendment's other balance of this holding may already leave shares in doubt.
            balance.SharesInDoubt = Math.Max(balance.SharesInDoubt, gainedElsewhere);
            doubt -= gainedElsewhere;
        }
    }

    private static long UnexplainedGain(
        IEnumerable<InsiderHoldingBalance> lane,
        int stated,
        bool isAnotherClass,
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
                .Where(row => IsEarned(row, isAnotherClass))
                .Sum(row => InsiderHoldings.Adjusted(row.Shares, row, splits));
            if (filing.Key > stated)
                gained += Math.Max(0, closing - known - earned);
            known = closing;
        }
        return gained;
    }

    // Shares converted into another class may be the omitted ones.
    private static bool IsEarned(InsiderTransaction row, bool isAnotherClass) =>
        row.AcquiredDisposed == AcquiredDisposed.Acquired
        && (
            row.TransactionCode is TransactionCode.Purchase or TransactionCode.Award
            || (
                !isAnotherClass
                && row.TransactionCode is TransactionCode.Conversion or TransactionCode.Exercise
            )
        );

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
