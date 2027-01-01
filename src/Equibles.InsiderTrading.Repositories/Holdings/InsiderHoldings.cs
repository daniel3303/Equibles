using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories.Holdings.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Counts an issuer's insider holdings once each, however many insiders report them: a fund, its
/// manager and the director who controls it all file the same shares.
/// <para>
/// Reports join only on a proven link. Each balance belongs to its record holder, known from a
/// direct report, from a nature of ownership that is exactly the legal name of a reporting person or
/// 13F filer, or from a note bound to the row that names one of them as the holder. Reports of one
/// holder join when their balances agree or run on from each other, and the newest closing counts.
/// Equal numbers alone join nothing: directors often get equal grants.
/// </para>
/// <para>
/// What looks repeated but is not proven stays counted in
/// <see cref="InsiderHoldingsCount.Shares"/> and is removed from
/// <see cref="InsiderHoldingsCount.LowestShares"/>, so a caller sees how far the two lie apart.
/// </para>
/// </summary>
public static class InsiderHoldings
{
    internal const string NotedVehicle = "NOTE";

    // Filers round fractional shares on their own, and a split restates each balance apart.
    private const long RoundingTolerance = 1;

    // A later filing that gains this much of an omitted vehicle's balance, other than by buying or
    // by award, may hold that vehicle's shares under another name.
    private const decimal AbsorbedShare = 0.1m;

    /// <summary>
    /// The issuer's insider total with every proven repeat removed, and the lowest it could be.
    /// </summary>
    /// <param name="filings">The issuer's filings known by the date the count is for.</param>
    /// <param name="institutions">The names of the quarter's 13F filers.</param>
    /// <param name="institutionCiks">Their CIKs, without leading zeros: their blocks are left out.</param>
    public static InsiderHoldingsCount Count(
        IReadOnlyCollection<InsiderHoldingsFiling> filings,
        InsiderHolderDirectory institutions,
        IReadOnlySet<string> institutionCiks,
        List<StockSplit> splits
    )
    {
        var ordered = filings
            .Select(filing =>
                (
                    Filing: filing,
                    Rows: filing
                        .Rows.Where(row => InsiderShareTitles.IsCommon(row.SecurityTitle))
                        .ToList()
                )
            )
            .Where(filing => filing.Rows.Count > 0)
            .OrderBy(filing => filing.Rows.Max(row => row.TransactionDate))
            .ThenBy(filing => filing.Rows[0].FilingDate)
            .ThenBy(filing => filing.Rows[0].AccessionNumber, StringComparer.Ordinal)
            .ToList();
        var persons = InsiderHolderDirectory.OfReportingPersons(
            ordered.SelectMany(filing => Signers(filing.Filing))
        );
        var balances = ordered
            .SelectMany(
                (filing, index) =>
                    Read(filing.Filing, filing.Rows, index, persons, institutions, splits)
            )
            .ToList();
        AssignJointBlocks(balances);

        var groups = JoinReportsOfOneHolder(balances);
        // A block a 13F filer reports as its own, or holds, is left out under every other name too.
        var blocks = Current(balances, splits)
            .Where(balance => !IsInterestEnded(balance))
            .GroupBy(groups.Root)
            .ToLookup(block =>
                block.Any(balance =>
                    institutionCiks.Contains(balance.Owner)
                    || (balance.Holder != null && institutionCiks.Contains(balance.Holder))
                )
            );
        var holdings = blocks[false].SelectMany(Separate).ToList();

        var shares = holdings.Sum(holding => holding[0].Shares);
        var surplus = InsiderHoldingSuspicions.Surplus(
            holdings,
            blocks[true].SelectMany(Separate).ToList(),
            persons
        );
        return new InsiderHoldingsCount(shares, shares - surplus);
    }

    private static IEnumerable<(string Cik, string Name)> Signers(InsiderHoldingsFiling filing) =>
        filing.ReportingOwners is { Count: > 0 } owners
            ? owners.Select(owner => (owner.Cik, owner.Name)).Append((filing.OwnerCik, null))
            : [(filing.OwnerCik, filing.OwnerName)];

    private static IEnumerable<InsiderHoldingBalance> Read(
        InsiderHoldingsFiling filing,
        List<InsiderTransaction> rows,
        int index,
        InsiderHolderDirectory persons,
        InsiderHolderDirectory institutions,
        List<StockSplit> splits
    )
    {
        var signers = Signers(filing).Select(signer => signer.Cik).ToHashSet();
        // An indirect row of a person who files alone is never held by that person.
        var reporter = signers.Count == 1 ? filing.OwnerCik : null;
        foreach (var balance in InsiderPositionBalances.ResolveBalances(rows))
        {
            var closing = balance.Closing;
            var first = balance
                .Rows.OrderBy(row => row.TransactionDate)
                .ThenBy(row => row.TransactionOrder)
                .First();
            var direct = closing.OwnershipNature == OwnershipNature.Direct;
            var vehicle = direct ? "" : InsiderHolderNames.Vehicle(closing.NatureOfOwnership);
            var notes = BoundNotes(closing, filing.Notes);
            yield return new InsiderHoldingBalance
            {
                Filing = index,
                Owner = filing.OwnerCik,
                Signers = signers,
                Closing = closing,
                Rows = balance.Rows,
                Shares = Adjusted(closing.SharesOwnedAfter, closing, splits),
                Opening =
                    first.TransactionCode == TransactionCode.Holding
                        ? null
                        : Adjusted(InsiderPositionBalances.BalanceBefore(first), first, splits),
                Vehicle = vehicle,
                Notes = notes,
                Holder =
                    direct && reporter != null
                        ? reporter
                        : NamedHolder(vehicle, reporter, filing.OwnerCik, persons, institutions)
                            ?? NotedHolder(
                                closing,
                                vehicle,
                                notes,
                                reporter,
                                persons,
                                institutions
                            ),
            };
        }
    }

    // Only the notes the row itself cites on its ownership nature, or on its balance when the nature
    // cites none: a note pooled from a price says nothing about the holder.
    private static List<string> BoundNotes(
        InsiderTransaction row,
        IReadOnlyDictionary<string, string> notes
    )
    {
        if (notes == null)
            return [];
        var ids = row.OwnershipNatureFootnoteIds is { Count: > 0 } nature
            ? nature
            : row.BalanceFootnoteIds ?? [];
        return ids.Where(notes.ContainsKey).Select(id => notes[id]).ToList();
    }

    private static string NamedHolder(
        string vehicle,
        string reporter,
        string owner,
        InsiderHolderDirectory persons,
        InsiderHolderDirectory institutions
    )
    {
        if (vehicle.Length == 0)
            return null;
        var named = persons.Find(vehicle);
        if (named.Count == 0)
            named = institutions.Find(vehicle);
        if (named.Count == 0 || (reporter != null && named.Contains(reporter)))
            return null;
        return named.Where(cik => cik != owner).Min(StringComparer.Ordinal)
            ?? named.Min(StringComparer.Ordinal);
    }

    // A vehicle stated in full is the filer's own answer; notes are read only where it states none.
    private static string NotedHolder(
        InsiderTransaction row,
        string vehicle,
        List<string> notes,
        string reporter,
        InsiderHolderDirectory persons,
        InsiderHolderDirectory institutions
    )
    {
        if (InsiderHolderNames.IsSpecific(vehicle))
            return null;
        var holders = notes
            .Select(note =>
                InsiderHoldingNotes.Holder(
                    note,
                    [persons, institutions],
                    reporter,
                    row.SharesOwnedAfter
                )
            )
            .Where(holder => holder != null)
            .Distinct()
            .ToList();
        return holders.Count == 1 ? holders[0] : null;
    }

    // A joint filing's direct row is held by one of its signers without saying which. It is the
    // signer another report names as holder of that same balance, if only one fits.
    private static void AssignJointBlocks(List<InsiderHoldingBalance> balances)
    {
        var named = balances
            .Where(balance => !balance.IsDirect && balance.Holder != null)
            .ToLookup(balance => balance.Holder);
        var blocks = balances
            .Where(balance => balance.IsDirect && balance.IsJoint && balance.Holder == null)
            .GroupBy(balance =>
                (balance.Owner, string.Join(',', balance.Signers.Order(StringComparer.Ordinal)))
            );
        foreach (var block in blocks)
        {
            var holders = block
                .First()
                .Signers.Where(signer =>
                    named[signer].Any(report => block.Any(balance => SameBlock(report, balance)))
                )
                .ToList();
            if (holders.Count != 1)
                continue;
            foreach (var balance in block)
                balance.Holder = holders[0];
        }
    }

    private static InsiderHoldingGroups JoinReportsOfOneHolder(List<InsiderHoldingBalance> balances)
    {
        var groups = new InsiderHoldingGroups();
        foreach (
            var reports in balances
                .Where(balance => balance.Holder != null)
                .GroupBy(balance => balance.Holder)
        )
        {
            // One person's successive reports of one vehicle follow the same block, unless a filing
            // splits the vehicle into several.
            var successive = reports
                .GroupBy(balance => balance.Lane)
                .Select(lane =>
                    lane.GroupBy(balance => balance.Filing)
                        .Where(filing => filing.Count() == 1)
                        .Select(filing => filing.Single())
                        .ToList()
                );
            foreach (var single in successive)
            {
                for (var index = 1; index < single.Count; index++)
                    groups.Join(single[index], single[index - 1]);
            }

            // Only balances near this one's closing or opening can be its block, so the rest of a
            // long history is never compared.
            var byShares = reports.ToLookup(balance => balance.Shares);
            foreach (var report in reports)
            {
                var near = Near(byShares, report.Shares)
                    .Concat(Near(byShares, report.Opening ?? report.Shares))
                    .Where(other => report.Lane != other.Lane && SameBlock(report, other));
                foreach (var other in near)
                    groups.Join(report, other);
            }
        }
        return groups;
    }

    private static IEnumerable<InsiderHoldingBalance> Near(
        ILookup<long, InsiderHoldingBalance> byShares,
        long shares
    ) => byShares[shares - 1].Concat(byShares[shares]).Concat(byShares[shares + 1]);

    private static bool SameBlock(InsiderHoldingBalance left, InsiderHoldingBalance right) =>
        (left.Shares > 0 && Agrees(left.Shares, right.Shares))
        || Continues(left, right)
        || Continues(right, left);

    private static bool Continues(InsiderHoldingBalance later, InsiderHoldingBalance earlier) =>
        later.Opening is > 0 and var opening
        && later.Closing.TransactionDate >= earlier.Closing.TransactionDate
        && Agrees(opening, earlier.Shares);

    internal static bool Agrees(long left, long right) =>
        Math.Abs(left - right) <= RoundingTolerance;

    // Each person's newest word on each lane. A lane the newest filing leaves out keeps its last
    // balance only while nothing in the later filings could be those shares.
    private static IEnumerable<InsiderHoldingBalance> Current(
        List<InsiderHoldingBalance> balances,
        List<StockSplit> splits
    )
    {
        var direct = balances
            .Where(balance => balance.IsDirect)
            .ToLookup(balance => balance.Shares);
        // An unnamed vehicle whose balance another person reports directly ("By Spouse") is theirs to
        // keep current: once its reporter drops it, their own reports say what it holds.
        bool IsAnothersOwn(InsiderHoldingBalance balance) =>
            !balance.IsDirect
            && balance.Holder == null
            && balance.Shares > 0
            && Near(direct, balance.Shares).Any(other => other.Owner != balance.Owner);

        var persons = balances.GroupBy(balance => balance.Owner).Select(person => person.ToList());
        foreach (var reports in persons)
        {
            var newest = reports.Max(balance => balance.Filing);
            var closings = reports
                .GroupBy(balance => balance.Lane)
                .Select(lane => lane.GroupBy(balance => balance.Filing).MaxBy(filing => filing.Key))
                .Where(closing =>
                    closing.Key == newest
                    || (
                        !closing.Any(IsAnothersOwn)
                        && !IsReplaced(closing.ToList(), closing.Key, reports, splits)
                    )
                );
            foreach (var balance in closings.SelectMany(closing => closing))
                yield return balance;
        }
    }

    // A person can stop reporting a block its holder still owns (a trustee steps down), so a zero
    // says the block is gone only when the holder signs the filing or the shares were sold.
    private static bool IsInterestEnded(InsiderHoldingBalance balance) =>
        balance.Shares == 0
        && !balance.IsDirect
        && balance.Holder != null
        && !balance.Signers.Contains(balance.Holder)
        && balance.Closing.TransactionCode != TransactionCode.Sale;

    private static bool IsReplaced(
        List<InsiderHoldingBalance> omitted,
        int stated,
        List<InsiderHoldingBalance> reports,
        List<StockSplit> splits
    )
    {
        var total = omitted.Sum(balance => balance.Shares);
        // A lane closed at nothing still says its block is gone.
        if (total <= 0)
            return false;
        var amounts = omitted
            .Where(balance => balance.Shares > 0)
            .Select(balance => balance.Shares)
            .Append(total)
            .ToList();
        bool Matches(long shares) => amounts.Any(amount => Agrees(amount, shares));

        var lane = omitted[0].Lane;
        var others = reports.Where(balance => balance.Lane != lane).ToList();
        // A row that starts from the omitted balance, or a later one that closes at it, continues it.
        bool StartsFrom(InsiderTransaction row) =>
            row.TransactionCode != TransactionCode.Holding
            && Matches(Adjusted(InsiderPositionBalances.BalanceBefore(row), row, splits));
        if (
            others
                .Where(balance => balance.Filing >= stated)
                .Any(balance =>
                    balance.Rows.Any(row =>
                        StartsFrom(row)
                        || (
                            balance.Filing > stated
                            && Matches(Adjusted(row.SharesOwnedAfter, row, splits))
                        )
                    )
                )
        )
            return true;

        foreach (var other in others.GroupBy(balance => balance.Lane))
        {
            long known = 0;
            long unexplained = 0;
            foreach (
                var filing in other.GroupBy(balance => balance.Filing).OrderBy(filing => filing.Key)
            )
            {
                var closing = filing.Sum(balance => balance.Shares);
                if (filing.Key > stated)
                    unexplained +=
                        closing
                        - known
                        - filing
                            .SelectMany(balance => balance.Rows)
                            .Where(IsEarned)
                            .Sum(row => Adjusted(row.Shares, row, splits));
                known = closing;
            }
            if (unexplained >= AbsorbedShare * total)
                return true;
        }
        return false;
    }

    private static bool IsEarned(InsiderTransaction row) =>
        row.AcquiredDisposed == AcquiredDisposed.Acquired
        && row.TransactionCode
            is TransactionCode.Purchase
                or TransactionCode.Award
                or TransactionCode.Conversion
                or TransactionCode.Exercise;

    // One holding per group, its newest closing first. Several balances one person files in one lane
    // are that many holdings, whatever joined their earlier reports.
    private static IEnumerable<List<InsiderHoldingBalance>> Separate(
        IGrouping<InsiderHoldingBalance, InsiderHoldingBalance> group
    )
    {
        var reports = group.ToList();
        if (reports.Select(balance => balance.Lane).Distinct().Count() == 1)
            return reports.Select(balance => new List<InsiderHoldingBalance> { balance });
        return
        [
            [
                .. reports
                    .OrderByDescending(balance => balance.Closing.TransactionDate)
                    .ThenByDescending(balance => balance.Closing.FilingDate)
                    .ThenByDescending(balance => balance.IsDirect)
                    .ThenByDescending(
                        balance => balance.Closing.AccessionNumber,
                        StringComparer.Ordinal
                    )
                    .ThenByDescending(balance => balance.Closing.TransactionOrder),
            ],
        ];
    }

    private static long Adjusted(long shares, InsiderTransaction row, List<StockSplit> splits) =>
        SplitAdjustment.AdjustShareCount(shares, row.TransactionDate, splits);
}
