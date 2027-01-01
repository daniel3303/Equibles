using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Finds holdings that may be one without proof. Each sign is a structure in the filings: a vehicle
/// two persons both name, a note that names the other's holder, two persons who each report the
/// other's balance, a trade both report. Equal balances alone are no sign.
/// </summary>
internal static class InsiderHoldingSuspicions
{
    // Pay arrives in equal grants, so an equal award or its tax sale is no shared event.
    private static readonly HashSet<TransactionCode> PayCodes =
    [
        TransactionCode.Award,
        TransactionCode.Conversion,
        TransactionCode.Exercise,
        TransactionCode.TaxPayment,
        TransactionCode.Holding,
    ];

    /// <summary>
    /// The shares counted more than once if every suspicion holds: of each suspected set, all but the
    /// newest closing. <paramref name="holdings"/> are proven holdings, newest report first.
    /// </summary>
    public static long Surplus(
        IReadOnlyList<List<InsiderHoldingBalance>> holdings,
        InsiderHolderDirectory persons
    )
    {
        var held = holdings
            .Where(reports => reports[0].Shares > 0)
            .Select(reports => new Holding(reports, persons))
            .ToList();
        var sets = new InsiderHoldingGroups();
        for (var left = 0; left < held.Count; left++)
        for (var right = left + 1; right < held.Count; right++)
            if (MayBeOne(held[left], held[right], held))
                sets.Join(held[left].Newest, held[right].Newest);

        return held.Select(holding => holding.Newest)
            .GroupBy(sets.Root)
            .Sum(set =>
                set.Sum(balance => balance.Shares)
                - set.OrderByDescending(balance => balance.Closing.TransactionDate)
                    .ThenByDescending(balance => balance.Closing.FilingDate)
                    .ThenByDescending(balance => balance.Shares)
                    .First()
                    .Shares
            );
    }

    private static bool MayBeOne(Holding left, Holding right, List<Holding> all)
    {
        var (a, b) = (left.Newest, right.Newest);
        if (a.Lane == b.Lane)
            return false;
        if (left.Vehicles.Overlaps(right.Vehicles))
            return true;
        var anyIndirect = !a.IsDirect || !b.IsDirect;
        // One named holder, but balances that never agreed.
        if (anyIndirect && a.Holder != null && a.Holder == b.Holder)
            return true;
        if (!InsiderHoldings.Agrees(a.Shares, b.Shares))
            return false;
        if (a.Owner != b.Owner && a.IsDirect != b.IsDirect && Reciprocal(a, b, all))
            return true;
        if (a.Filing == b.Filing)
            return false;
        if (a.Owner != b.Owner && (a.IsJoint || b.IsJoint) && a.Signers.Overlaps(b.Signers))
            return true;
        if (!anyIndirect)
            return false;
        return left.Trades.Overlaps(right.Trades)
            || left.Mentions.Overlaps(right.Persons)
            || right.Mentions.Overlaps(left.Persons)
            || left.Mentions.Overlaps(right.Mentions)
            || (
                !a.IsDirect
                && !b.IsDirect
                && a.Closing.TransactionDate != b.Closing.TransactionDate
            );
    }

    // Each of two persons reports a direct balance the other reports indirectly.
    private static bool Reciprocal(
        InsiderHoldingBalance a,
        InsiderHoldingBalance b,
        List<Holding> all
    ) =>
        all.Any(mine =>
            mine.Newest.Owner == a.Owner
            && mine.Newest.IsDirect != a.IsDirect
            && all.Any(theirs =>
                theirs.Newest.Owner == b.Owner
                && theirs.Newest.IsDirect != b.IsDirect
                && InsiderHoldings.Agrees(mine.Newest.Shares, theirs.Newest.Shares)
            )
        );

    private sealed class Holding
    {
        public Holding(List<InsiderHoldingBalance> reports, InsiderHolderDirectory persons)
        {
            Newest = reports[0];
            Vehicles = reports
                .Where(report => InsiderHolderNames.IsSpecific(report.Vehicle))
                .Select(report => report.Vehicle)
                .ToHashSet();
            Persons = reports.Select(report => report.Owner).ToHashSet();
            Persons.UnionWith(Newest.Signers);
            if (Newest.Holder != null)
                Persons.Add(Newest.Holder);
            Mentions = reports
                .SelectMany(report =>
                    report
                        .Notes.SelectMany(note => InsiderHoldingNotes.Mentioned(note, persons))
                        .Where(cik => report.IsJoint || cik != report.Owner)
                )
                .ToHashSet();
            Trades = reports
                .SelectMany(report => report.Rows)
                .Where(row => !PayCodes.Contains(row.TransactionCode))
                .Select(row =>
                    (
                        row.TransactionDate,
                        row.TransactionCode,
                        row.Shares,
                        row.AcquiredDisposed,
                        row.SharesOwnedAfter
                    )
                )
                .ToHashSet();
        }

        public InsiderHoldingBalance Newest { get; }
        public HashSet<string> Vehicles { get; }
        public HashSet<string> Persons { get; }

        /// <summary>The issuer's reporting persons its notes name in any role.</summary>
        public HashSet<string> Mentions { get; }

        public HashSet<(
            DateOnly Date,
            TransactionCode Code,
            long Shares,
            AcquiredDisposed Side,
            long After
        )> Trades { get; }
    }
}
