using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Finds holdings that may be one without proof. Each sign is a structure in the filings: a vehicle
/// two persons both name, in the nature of ownership or in a note and whatever the balances; a note
/// that names the other's holder; two persons who each report the other's balance; a trade both
/// report. Equal balances alone are no sign.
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
    /// newest closing, and every one where the set may be a 13F filer's block, and of a block kept
    /// what an omitted report or a 13F filer's management leaves in doubt.
    /// </summary>
    /// <param name="holdings">The proven holdings that count, each with its newest report first.</param>
    /// <param name="institutional">The 13F filers' blocks already left out, in the same form.</param>
    /// <param name="contested">
    /// Balances that may continue one of another name (<see cref="InsiderHoldingBalance.MayContinue"/>).
    /// </param>
    public static long Surplus(
        IReadOnlyList<List<InsiderHoldingBalance>> holdings,
        IReadOnlyList<List<InsiderHoldingBalance>> institutional,
        IReadOnlyList<InsiderHoldingBalance> contested,
        InsiderHolderDirectory persons,
        IReadOnlySet<string> institutionCiks
    )
    {
        var held = Read(holdings);
        var counted = held.Count;
        held.AddRange(Read(institutional));
        var sets = new InsiderHoldingGroups();
        for (var left = 0; left < counted; left++)
        {
            for (var right = left + 1; right < held.Count; right++)
                if (MayBeOne(held[left], held[right], held))
                    sets.Join(held[left].Newest, held[right].Newest);
        }

        // A 13F filer that co-signs without leading the filing proves no overlap, but the block may be
        // in its own report.
        var leftOut = held.Skip(counted)
            .Concat(held.Take(counted).Where(holding => holding.MayBeOf(institutionCiks, persons)))
            .Select(holding => sets.Root(holding.Newest))
            .ToHashSet();
        var setOf = held.Take(counted)
            .ToDictionary(holding => holding, holding => sets.Root(holding.Newest));
        var lowest = Lowest(setOf);
        foreach (var later in contested)
        {
            // Spent already where another balance took its place, so no closing is taken off twice.
            var earlier = setOf.Keys.FirstOrDefault(holding => holding.Counts(later.MayContinue));
            if (earlier == null)
                continue;
            // The later balance then stands where the earlier one stood, and not also beside the other
            // shares of the holder it names: whichever reading leaves fewer shares is the lowest.
            var continued = new Dictionary<Holding, InsiderHoldingBalance>(setOf);
            continued.Remove(earlier);
            if (setOf.Keys.FirstOrDefault(holding => holding.Reports(later)) is { } taking)
                continued[taking] = setOf[earlier];
            if (Lowest(continued) is var fewer && fewer < lowest)
                (setOf, lowest) = (continued, fewer);
        }
        return held.Take(counted).Sum(holding => holding.Newest.Shares) - lowest;

        long Lowest(Dictionary<Holding, InsiderHoldingBalance> sets) =>
            sets.GroupBy(holding => holding.Value, holding => holding.Key)
                .Where(set => !leftOut.Contains(set.Key))
                .Sum(Certain);

        // The newest closing of a set is the one that counts, less what of it is itself in doubt.
        static long Certain(IGrouping<InsiderHoldingBalance, Holding> set)
        {
            var kept = set.OrderByDescending(holding => holding.Newest.Closing.TransactionDate)
                .ThenByDescending(holding => holding.Newest.Closing.FilingDate)
                .ThenByDescending(holding => holding.Newest.Shares)
                .First();
            // Every report of the set is then of the kept block, so the widest role any of them
            // states stands for all; the two doubts never take more than the block.
            var doubt = kept.SharesInDoubt + set.Max(holding => holding.SharesManaged);
            return kept.Newest.Shares - Math.Min(kept.Newest.Shares, doubt);
        }

        List<Holding> Read(IReadOnlyList<List<InsiderHoldingBalance>> reported) =>
            reported
                .Where(reports => reports[0].Shares > 0)
                .Select(reports => new Holding(reports, persons))
                .ToList();
    }

    private static bool MayBeOne(Holding left, Holding right, List<Holding> all)
    {
        var (a, b) = (left.Newest, right.Newest);
        if (left.Lane == right.Lane)
            return false;
        // Two stated classes are two securities, whoever holds them.
        if (a.ShareClass.Length > 0 && b.ShareClass.Length > 0 && a.ShareClass != b.ShareClass)
            return false;
        if (a.Filing != b.Filing && left.Vehicles.Overlaps(right.Vehicles))
            return true;
        // One named holder, but balances that never agreed.
        if (a.Holder != null && a.Holder == b.Holder)
            return true;
        var anyIndirect = !a.IsDirect || !b.IsDirect;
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
            || left.StatedHolders.Overlaps(right.StatedHolders)
            || left.Mentions.Overlaps(right.Persons)
            || right.Mentions.Overlaps(left.Persons)
            || left.Mentions.Overlaps(right.Mentions)
            || (
                !a.IsDirect && !b.IsDirect && a.Closing.TransactionDate != b.Closing.TransactionDate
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
        private readonly List<InsiderHoldingBalance> _reports;

        public Holding(List<InsiderHoldingBalance> reports, InsiderHolderDirectory persons)
        {
            Newest = reports[0];
            Lane = Newest.Lane;
            _reports = reports;
            SharesInDoubt = reports.Min(report => report.SharesInDoubt);
            SharesManaged = reports.Max(report => report.SharesManaged);
            Vehicles = reports
                .Where(report => InsiderHolderNames.IsSpecific(report.Vehicle))
                .Select(report => report.Vehicle)
                .Concat(
                    reports
                        .SelectMany(report => report.Notes)
                        .SelectMany(InsiderHoldingNotes.StatedEntities)
                )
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
            StatedHolders = reports
                .SelectMany(report => report.Notes)
                .SelectMany(InsiderHoldingNotes.StatedHolders)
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

        /// <summary>
        /// Whether a 13F filer signs one of its joint reports and nothing shows it is a person's own.
        /// </summary>
        public bool MayBeOf(IReadOnlySet<string> institutions, InsiderHolderDirectory persons) =>
            _reports.Any(report => report.IsJoint && report.Signers.Overlaps(institutions))
            && !(Newest.Holder != null && persons.IsPerson(Newest.Holder))
            && !InsiderHolderNames.IsPersonal(Newest.Vehicle);

        /// <summary>Whether it counts at this closing of one of its reports.</summary>
        public bool Counts(InsiderTransaction closing) => InsiderHoldings.Counts(_reports, closing);

        /// <summary>Whether it is this balance, or what a later filing says of its vehicle.</summary>
        public bool Reports(InsiderHoldingBalance balance) =>
            _reports.Contains(balance)
            || (Newest.Lane == balance.Lane && Newest.Filing > balance.Filing);

        public InsiderHoldingBalance Newest { get; }
        public InsiderHoldingLane Lane { get; }
        public long SharesInDoubt { get; }
        public long SharesManaged { get; }

        /// <summary>The entities its natures of ownership and notes say hold it.</summary>
        public HashSet<string> Vehicles { get; }
        public HashSet<string> Persons { get; }

        /// <summary>The issuer's reporting persons its notes name in any role.</summary>
        public HashSet<string> Mentions { get; }

        /// <summary>How its notes begin the name of the holder, in the closed set or not.</summary>
        public HashSet<string> StatedHolders { get; }

        public HashSet<(
            DateOnly Date,
            TransactionCode Code,
            long Shares,
            AcquiredDisposed Side,
            long After
        )> Trades { get; }
    }
}
