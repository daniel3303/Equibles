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
    // Filers round fractional shares on their own, and a split restates each balance apart.
    private const long RoundingTolerance = 1;

    /// <summary>
    /// The issuer's insider total with every proven repeat removed, and the lowest it could be.
    /// </summary>
    /// <param name="filings">The issuer's filings known by the date the count is for.</param>
    /// <param name="issuer">The issuer itself, which no note can name as another holder's manager.</param>
    /// <param name="institutions">The names of the quarter's 13F filers.</param>
    /// <param name="institutionCiks">Their CIKs, without leading zeros: their blocks are left out.</param>
    public static InsiderHoldingsCount Count(
        IReadOnlyCollection<InsiderHoldingsFiling> filings,
        InsiderHoldingsIssuer issuer,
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
            .ToList();
        // An original and its amendments are one report, as new as its newest row.
        var reports = ordered
            .GroupBy(filing =>
                filing.Filing.Family == null
                    ? (object)filing.Filing
                    : (filing.Filing.OwnerCik, filing.Filing.Family)
            )
            .Select(family =>
                family
                    .OrderBy(filing => filing.Rows[0].IsAmendment)
                    .ThenBy(filing => filing.Rows[0].FilingDate)
                    .ThenBy(filing => filing.Rows[0].AccessionNumber, StringComparer.Ordinal)
                    .ToList()
            )
            .OrderBy(family => family.Max(filing => filing.Rows.Max(row => row.TransactionDate)))
            .ThenBy(family => family.Max(filing => filing.Rows[0].FilingDate))
            .ThenBy(
                family =>
                    family
                        .Select(filing => filing.Rows[0].AccessionNumber)
                        .Max(StringComparer.Ordinal),
                StringComparer.Ordinal
            )
            .ToList();
        var persons = InsiderHolderDirectory.OfReportingPersons(
            ordered.SelectMany(filing => Signers(filing.Filing))
        );
        var classes = ordered
            .SelectMany(filing => filing.Rows)
            .Select(row => InsiderShareTitles.Designation(row.SecurityTitle))
            .Where(stated => stated.Length > 0)
            .Distinct()
            .Count();
        var shortNames = new Dictionary<string, HashSet<string>>();
        var balances = new List<InsiderHoldingBalance>();
        foreach (var (index, family) in reports.Index())
        {
            var read = new List<List<InsiderHoldingBalance>>();
            foreach (var (filing, rows) in family)
            {
                // Short names stand for what their own filing says, so those of earlier ones are
                // kept apart, never read.
                var before = shortNames.GetValueOrDefault(filing.OwnerCik) ?? [];
                var aliases = new InsiderVehicleAliases(
                    InsiderVehicleNames.Definitions(filing.Notes?.Values ?? []),
                    before
                );
                read.Add(
                    Read(filing, rows, index, aliases, persons, institutions, splits, classes)
                        .ToList()
                );
                shortNames[filing.OwnerCik] = [.. before, .. aliases.Here.Keys];
            }
            balances.AddRange(Counted(read, splits));
        }
        AssignJointBlocks(balances);

        var groups = JoinReportsOfOneHolder(balances);
        // A block a 13F filer reports as its own, or holds, is left out under every other name too.
        var blocks = InsiderOmittedHoldings
            .Current(balances, splits)
            .Where(balance => !IsInterestEnded(balance))
            .GroupBy(groups.Root)
            .ToLookup(block =>
                block.Any(balance =>
                    institutionCiks.Contains(balance.Owner)
                    || (balance.Holder != null && institutionCiks.Contains(balance.Holder))
                )
            );
        var holdings = blocks[false].SelectMany(Separate).ToList();

        foreach (var balance in holdings.SelectMany(reports => reports))
            balance.SharesManaged = InsiderHoldingAdvisers.SharesManaged(
                balance,
                issuer,
                institutions,
                persons
            );

        var contested = balances.Where(balance => balance.MayContinue != null).ToList();
        var shares = holdings.Sum(holding => holding[0].Shares);
        var surplus = InsiderHoldingSuspicions.Surplus(
            holdings,
            blocks[true].SelectMany(Separate).ToList(),
            contested,
            persons,
            institutionCiks
        );
        return new InsiderHoldingsCount(shares, shares - surplus)
        {
            UndecidedOrders = ordered.Sum(filing =>
                InsiderPositionBalances.UndecidedOrders(filing.Rows)
            ),
            ContestedBalances = contested
                .Select(balance => balance.MayContinue)
                .Distinct()
                .Count(closing => holdings.Exists(holding => Counts(holding, closing))),
        };
    }

    /// <summary>Whether the holding counts at this closing, whoever reports it.</summary>
    internal static bool Counts(List<InsiderHoldingBalance> holding, InsiderTransaction closing) =>
        holding.Find(report => report.Closing == closing) is { } stated
        && Agrees(stated.Shares, holding[0].Shares);

    private static IEnumerable<(string Cik, string Name)> Signers(InsiderHoldingsFiling filing) =>
        filing.ReportingOwners is { Count: > 0 } owners
            ? owners.Select(owner => (owner.Cik, owner.Name)).Append((filing.OwnerCik, null))
            : [(filing.OwnerCik, filing.OwnerName)];

    // Where an amendment and the rows it left standing close one holding apart, one closing counts and
    // the difference stays beside it in doubt (InsiderFamilyBalances).
    private static IEnumerable<InsiderHoldingBalance> Counted(
        List<List<InsiderHoldingBalance>> family,
        List<StockSplit> splits
    )
    {
        if (family.Count < 2)
            return family.SelectMany(filing => filing);
        var rows = family.ToDictionary(
            filing => filing[0].Closing.AccessionNumber ?? "",
            filing => filing
        );
        var vehicles = family
            .SelectMany(filing => filing)
            .Where(balance => balance.IsNotedOnly && balance.NotedVehicle != null)
            .ToDictionary(balance => balance.Closing, balance => balance.NotedVehicle);
        var closings = InsiderFamilyBalances.Combine(
            InsiderFamilyBalances
                .InFilingOrder(
                    family.Select(filing => filing.SelectMany(balance => balance.Rows).ToList())
                )
                .Select(filing =>
                    (
                        rows[filing[0].AccessionNumber ?? ""]
                            .Select(balance => balance.Closing)
                            .ToList(),
                        filing
                    )
                )
                .ToList(),
            (first, second) =>
                vehicles.TryGetValue(first, out var one)
                && vehicles.TryGetValue(second, out var other)
                && !InsiderVehicleNames.Alike(one, other)
        );
        var counted = closings.Rows.ToHashSet();
        var balances = family
            .SelectMany(filing => filing)
            .Where(balance => counted.Contains(balance.Closing))
            .ToList();
        foreach (var balance in balances)
            balance.SharesInDoubt = Math.Min(
                balance.Shares,
                Adjusted(
                    closings.InDoubt.GetValueOrDefault(balance.Closing.Id),
                    balance.Closing,
                    splits
                )
            );
        return balances;
    }

    private static IEnumerable<InsiderHoldingBalance> Read(
        InsiderHoldingsFiling filing,
        List<InsiderTransaction> rows,
        int index,
        InsiderVehicleAliases aliases,
        InsiderHolderDirectory persons,
        InsiderHolderDirectory institutions,
        List<StockSplit> splits,
        int classes
    )
    {
        var signers = Signers(filing).Select(signer => signer.Cik).ToHashSet();
        // An indirect row of a person who files alone is never held by that person.
        var reporter = signers.Count == 1 ? filing.OwnerCik : null;
        var pointers = rows.ToLookup(PointsAtNotes);
        // One person's direct shares are one balance; a joint filing's are its signers' several.
        var resolved = (
            reporter != null
                ? InsiderPositionBalances.ResolveBalances(pointers[false])
                :
                [
                    .. InsiderPositionBalances.ResolveBalances(
                        pointers[false].Where(row => !IsDirect(row))
                    ),
                    .. InsiderJointAllocations.Split(pointers[false].Where(IsDirect), filing.Notes),
                ]
        )
            .Select(balance => new InsiderPointerBalance(balance, null))
            .Concat(
                InsiderPointerBalances.Resolve(
                    pointers[true],
                    row => BoundNotes(row, filing.Notes),
                    HolderOf
                )
            );
        foreach (var (balance, named, mayContinue) in resolved)
        {
            var closing = balance.Closing;
            var first = balance.FollowsForm
                ? balance.Rows[0]
                : balance
                    .Rows.OrderBy(row => row.TransactionDate)
                    .ThenBy(row => row.TransactionOrder)
                    .First();
            var direct = IsDirect(closing);
            var designation = InsiderShareTitles.Designation(closing.SecurityTitle);
            var vehicle = direct ? "" : InsiderHolderNames.Vehicle(closing.NatureOfOwnership);
            var notes = BoundNotes(closing, filing.Notes);
            var pointsAtNotes = PointsAtNotes(closing);
            var noted = pointsAtNotes
                ? InsiderNotedVehicle.Read(notes, closing.SharesOwnedAfter, aliases)
                : null;
            var vehicleName = noted?.Name ?? named;
            yield return new InsiderHoldingBalance
            {
                Filing = index,
                Owner = filing.OwnerCik,
                OwnerName = filing.OwnerName,
                Signers = signers,
                Closing = closing,
                Rows = balance.Rows,
                Shares = Adjusted(closing.SharesOwnedAfter, closing, splits),
                Opening =
                    first.TransactionCode == TransactionCode.Holding
                        ? null
                        : Adjusted(InsiderPositionBalances.BalanceBefore(first), first, splits),
                // With one class on record, a title that leaves it out means that class.
                ShareClass = classes > 1 ? designation : "",
                Designation = designation,
                Vehicle = vehicle,
                Notes = notes,
                RowNotes =
                [
                    .. balance.Rows.SelectMany(row => BoundNotes(row, filing.Notes)).Distinct(),
                ],
                FilingNotes = filing.Notes?.Values.ToList() ?? [],
                PointsAtNotes = pointsAtNotes,
                HasUnnamedRow = pointsAtNotes && balance.Rows.Any(row => HolderOf(row) == null),
                NotedVehicle = vehicleName,
                MayContinue = mayContinue,
                NotedHolders = noted?.Worded ?? new HashSet<string>(),
                NotesNameOwner =
                    vehicleName != null && persons.Find(vehicleName).Contains(filing.OwnerCik),
                Holder =
                    direct && reporter != null
                        ? reporter
                        : NamedHolder(vehicle, reporter, persons, institutions)
                            ?? NotedHolder(
                                closing,
                                designation,
                                vehicle,
                                notes,
                                reporter,
                                persons,
                                institutions
                            ),
            };
        }

        // The holder a footnote-only row's own notes prove, or the vehicle they name exactly.
        string HolderOf(InsiderTransaction row)
        {
            var notes = BoundNotes(row, filing.Notes);
            var holder = NotedHolder(
                row,
                InsiderShareTitles.Designation(row.SecurityTitle),
                InsiderHolderNames.Vehicle(row.NatureOfOwnership),
                notes,
                reporter,
                persons,
                institutions
            );
            return holder != null
                ? "=" + holder
                : InsiderNotedVehicle.Read(notes, row.SharesOwnedAfter, aliases).Name;
        }
    }

    private static bool PointsAtNotes(InsiderTransaction row) =>
        !IsDirect(row)
        && InsiderHolderNames.PointsAtNotes(InsiderHolderNames.Vehicle(row.NatureOfOwnership));

    private static bool IsDirect(InsiderTransaction row) =>
        row.OwnershipNature == OwnershipNature.Direct;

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

    // A name registered to several holders selects none.
    private static string NamedHolder(
        string vehicle,
        string reporter,
        InsiderHolderDirectory persons,
        InsiderHolderDirectory institutions
    )
    {
        if (vehicle.Length == 0)
            return null;
        var named = persons.Find(vehicle).Concat(institutions.Find(vehicle)).ToHashSet();
        return named.Count == 1 && !named.Contains(reporter) ? named.Single() : null;
    }

    // A vehicle stated in full is the filer's own answer; notes are read only where it states none.
    private static string NotedHolder(
        InsiderTransaction row,
        string designation,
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
                    row.SharesOwnedAfter,
                    designation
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
        var unassigned = balances
            .Where(balance => balance.IsDirect && balance.IsJoint && balance.Holder == null)
            .GroupBy(balance =>
                (
                    balance.Owner,
                    balance.ShareClass,
                    string.Join(',', balance.Signers.Order(StringComparer.Ordinal))
                )
            )
            // One allocation a filing is one block over time; several are judged each alone.
            .SelectMany(series =>
                series.GroupBy(balance => balance.Filing).All(filing => filing.Count() == 1)
                    ? [series.ToList()]
                    : series.Select(balance => new List<InsiderHoldingBalance> { balance })
            );
        var assigned = unassigned
            .Select(block =>
                (
                    Block: block,
                    Holders: block[0]
                        .Signers.Where(signer =>
                            named[signer]
                                .Any(report => block.Any(balance => SameBlock(report, balance)))
                        )
                        .ToList()
                )
            )
            .Where(block => block.Holders.Count == 1)
            .ToList();
        foreach (var (block, holders) in assigned)
            block.ForEach(balance => balance.Holder = holders[0]);
    }

    private static InsiderHoldingGroups JoinReportsOfOneHolder(List<InsiderHoldingBalance> balances)
    {
        var groups = new InsiderHoldingGroups();
        foreach (
            var reports in balances
                .Where(balance => balance.Holder != null)
                .GroupBy(balance => (balance.Holder, balance.ShareClass))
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
        left.ShareClass == right.ShareClass
        && (
            (left.Shares > 0 && Agrees(left.Shares, right.Shares))
            || Continues(left, right)
            || Continues(right, left)
        );

    private static bool Continues(InsiderHoldingBalance later, InsiderHoldingBalance earlier) =>
        later.Opening is > 0 and var opening
        && later.Closing.TransactionDate >= earlier.Closing.TransactionDate
        && Agrees(opening, earlier.Shares);

    internal static bool Agrees(long left, long right) =>
        Math.Abs(left - right) <= RoundingTolerance;

    // A person can stop reporting a block its holder still owns (a trustee steps down), so a zero
    // says the block is gone only when the holder signs the filing or the shares were sold.
    private static bool IsInterestEnded(InsiderHoldingBalance balance) =>
        balance.Shares == 0
        && !balance.IsDirect
        && balance.Holder != null
        && !balance.Signers.Contains(balance.Holder)
        && balance.Closing.TransactionCode != TransactionCode.Sale;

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

    internal static long Adjusted(long shares, InsiderTransaction row, List<StockSplit> splits) =>
        SplitAdjustment.AdjustShareCount(shares, row.TransactionDate, splits);
}
