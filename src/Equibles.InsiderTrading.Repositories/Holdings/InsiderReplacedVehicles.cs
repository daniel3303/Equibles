using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Whether one person's later filings account for a balance of a vehicle they no longer list. Read
/// from the notes of footnote-only rows, which name their vehicle in one filing and not in the next.
/// </summary>
internal sealed partial class InsiderReplacedVehicles
{
    private static readonly HashSet<InsiderHoldingBalance> None = [];

    private readonly List<InsiderHoldingBalance> _reports;
    private readonly ILookup<InsiderHoldingLane, InsiderHoldingBalance> _noted;

    /// <param name="reports">Every balance one person reported, oldest filing first.</param>
    public InsiderReplacedVehicles(List<InsiderHoldingBalance> reports)
    {
        _reports = reports;
        _noted = reports.Where(balance => balance.IsNotedOnly).ToLookup(balance => balance.Lane);
    }

    /// <summary>
    /// The omitted balances that go on in a later footnote-only row, which is possible only where
    /// one of the two is not named exactly and the row can be no other vehicle. A row that merely
    /// could be theirs leaves them in doubt.
    /// </summary>
    public (IReadOnlySet<InsiderHoldingBalance> Replaced, bool IsInDoubt) GoOn(
        InsiderHoldingLane lane,
        List<InsiderHoldingBalance> omitted
    )
    {
        if (!_noted.Contains(lane))
            return (None, false);
        var stated = _noted[lane].Max(balance => balance.Filing);
        var mayGoOn = false;
        var replaced = new HashSet<InsiderHoldingBalance>();
        var ranOn = new HashSet<(InsiderHoldingLane, long)>();
        foreach (
            var later in _reports.Where(balance =>
                balance.Filing > stated
                && balance.IsNotedOnly
                && (balance.Shares != 0 || balance.Opening is not (null or 0))
                && CanBe(lane, balance)
            )
        )
        {
            // The rows of a newer filing that name nobody replace all the older ones that did not,
            // also where the same balance names its vehicle in another row.
            if (omitted[0].IsUnnamed && later.HasUnnamedRow)
                return (omitted.ToHashSet(), false);
            var worded = omitted.Where(balance => WordsAgree(balance, later)).ToList();
            if (worded.Count > 0)
            {
                replaced.UnionWith(worded);
                continue;
            }
            var ran = _noted
                .Select(other => other.Key)
                .Where(other => (other == lane || CanBe(other, later)) && RunsInto(other, later))
                .ToList();
            if (ran is [var only] && only == lane)
            {
                var start = Start(later);
                if (InsiderHoldings.Agrees(omitted.Sum(balance => balance.Shares), start))
                    replaced.UnionWith(omitted);
                // One vehicle goes on from one balance, however often later filings repeat it.
                else if (ranOn.Add((later.Lane, start)))
                    replaced.UnionWith(
                        omitted
                            .Where(balance => IsAt(balance, start) && !replaced.Contains(balance))
                            .Take(1)
                    );
            }
            else
                mayGoOn |= ran.Count == 0;
        }
        if (omitted.All(balance => balance.Shares == 0 || replaced.Contains(balance)))
            return (omitted.ToHashSet(), false);
        return (replaced, mayGoOn || replaced.Count > 0);
    }

    /// <summary>
    /// The omitted vehicles whose shares another balance gained: it opens higher than it closed by
    /// exactly what one of them, and no other, last held. A rise that could be several vehicles'
    /// proves none of them moved.
    /// </summary>
    /// <param name="omitted">Every vehicle a later filing leaves out, with its last balances.</param>
    public IEnumerable<InsiderHoldingLane> TakenOver(
        IReadOnlyCollection<(InsiderHoldingLane Lane, List<InsiderHoldingBalance> Closing)> omitted
    )
    {
        var rises = _reports
            .GroupBy(balance => balance.Lane)
            .SelectMany(Rises)
            .Select(rise =>
                omitted
                    .Where(vehicle =>
                        vehicle.Lane != rise.Later.Lane
                        && vehicle.Lane.ShareClass == rise.Later.ShareClass
                        && vehicle.Closing[0].Filing < rise.Later.Filing
                        && Amounts(vehicle.Closing)
                            .Any(shares => InsiderHoldings.Agrees(shares, rise.Shares))
                    )
                    .ToList()
            )
            .ToList();
        return rises
            .Where(vehicles => vehicles.Count == 1)
            .Select(vehicles => vehicles[0])
            // Two rises of this size leave open which one took the shares over.
            .Where(vehicle =>
                vehicle.Closing is [{ IsNotedOnly: true, NotedVehicle: not null }]
                && rises.Count(vehicles => vehicles.Contains(vehicle)) == 1
            )
            .Select(vehicle => vehicle.Lane);
    }

    // Unnamed balances share a lane, and each alone may be the one that moved.
    private static IEnumerable<long> Amounts(List<InsiderHoldingBalance> closing) =>
        closing
            .Select(balance => balance.Shares)
            .Where(shares => shares > 0)
            .Append(closing.Sum(balance => balance.Shares));

    // The shares a vehicle's running balance opens higher by than it last closed.
    private static IEnumerable<(InsiderHoldingBalance Later, long Shares)> Rises(
        IGrouping<InsiderHoldingLane, InsiderHoldingBalance> vehicle
    )
    {
        var filings = vehicle
            .GroupBy(balance => balance.Filing)
            .OrderBy(filing => filing.Key)
            .Select(filing => filing.ToList())
            .ToList();
        foreach (var (before, after) in filings.Zip(filings.Skip(1)))
        {
            if (
                before is [{ Shares: > 0 } earlier]
                && after is [{ Opening: { } opening and not 0 } later]
                && opening > earlier.Shares
            )
                yield return (later, opening - earlier.Shares);
        }
    }

    /// <summary>Whether a later filing's words say where the shares went.</summary>
    public bool AreAccountedFor(InsiderHoldingLane lane, List<InsiderHoldingBalance> omitted)
    {
        var vehicle = omitted[0];
        var name =
            vehicle.PointsAtNotes ? vehicle.NotedVehicle
            : InsiderHolderNames.IsSpecific(vehicle.Vehicle)
                ? InsiderVehicleNames.Key(vehicle.Closing.NatureOfOwnership)
            : null;
        if (name == null || (lane.IsDirect && !omitted.TrueForAll(balance => balance.IsOwnersOwn)))
            return false;
        if (SaysNoneIsHeld(vehicle, name))
            return true;
        var shares = omitted.Sum(balance => balance.Shares);
        return omitted.TrueForAll(balance => balance.IsNotedOnly && balance.NotedVehicle != null)
            && _reports
                .Where(later =>
                    later.Filing > vehicle.Filing && later.ShareClass == vehicle.ShareClass
                )
                .SelectMany(later => later.RowNotes)
                .Any(note => InsiderVehicleMoves.Accounts(note, name, vehicle.Designation, shares));
    }

    // A zero row that names no vehicle of its own tells of this one in its note, or a filing made
    // later says that nothing is held through it. Where the issuer has several classes, a note that
    // is on no row of this class must state it.
    private bool SaysNoneIsHeld(InsiderHoldingBalance omitted, string vehicle) =>
        _reports.Any(later =>
            later.Filing > omitted.Filing
            && later.ShareClass == omitted.ShareClass
            && later.IsNotedOnly
            && later.NotedVehicle == null
            && later.Shares == 0
            && later.Opening is null or 0
            && later.Notes.Any(note => InsiderVehicleMoves.Names(note, vehicle))
        )
        || _reports
            .Where(later => later.Closing.FilingDate > omitted.Closing.FilingDate)
            .GroupBy(later => later.Filing)
            .Any(filing =>
                // An original and its amendments are one report, each with notes of its own.
                filing
                    .SelectMany(later => later.FilingNotes)
                    .Distinct()
                    .Any(note =>
                        InsiderVehicleMoves.SaysNoneIsHeld(
                            note,
                            vehicle,
                            omitted.Designation,
                            mustStateClass: omitted.ShareClass.Length > 0
                                && !filing.Any(later =>
                                    later.ShareClass == omitted.ShareClass
                                    && later.RowNotes.Contains(note)
                                )
                        )
                    )
            );

    // The row may be the lane's vehicle: no name of the one conflicts with the other's, and no
    // earlier filing lists the two side by side.
    private bool CanBe(InsiderHoldingLane lane, InsiderHoldingBalance later)
    {
        var last = Last(lane, later);
        if (
            last.Count == 0
            || later.Lane == lane
            || last.Sum(balance => balance.Shares) == 0
            || last[0].IsUnnamed == later.IsUnnamed
            || lane.ShareClass != later.Lane.ShareClass
        )
            return false;
        var names = last.SelectMany(Names).ToHashSet();
        var laterNames = Names(later).ToHashSet();
        if (names.Count > 0 && laterNames.Count > 0)
        {
            if (!AnyAlike(names, laterNames))
                return false;
        }
        // A plan or a retirement account is no fund.
        else if (IsAccount(later) != last.Any(IsAccount))
            return false;
        return !IsListedBeside(lane, later);
    }

    private bool IsListedBeside(InsiderHoldingLane lane, InsiderHoldingBalance later)
    {
        var filings = _noted[lane].Select(balance => balance.Filing).ToHashSet();
        return _reports.Any(other =>
            filings.Contains(other.Filing)
            && other.PointsAtNotes
            && other.Lane != lane
            && other.Filing < later.Filing
            && other.Lane == later.Lane
            && (
                !later.IsUnnamed
                || (other.Shares != 0 && InsiderHoldings.Agrees(other.Shares, later.Shares))
                || (
                    later.Opening is { } opening and not 0
                    && other.Shares != 0
                    && InsiderHoldings.Agrees(other.Shares, opening)
                )
                || (Words(other).Length > 0 && Words(other) == Words(later))
            )
        );
    }

    // The lane's balances in the newest filing before the row's that lists them.
    private List<InsiderHoldingBalance> Last(InsiderHoldingLane lane, InsiderHoldingBalance later)
    {
        var earlier = _noted[lane].Where(balance => balance.Filing < later.Filing).ToList();
        return earlier.Count == 0
            ? []
            : earlier.FindAll(balance => balance.Filing == earlier.Max(other => other.Filing));
    }

    private bool RunsInto(InsiderHoldingLane lane, InsiderHoldingBalance later)
    {
        var last = Last(lane, later);
        var start = Start(later);
        return last.Any(balance => IsAt(balance, start))
            || InsiderHoldings.Agrees(last.Sum(balance => balance.Shares), start);
    }

    private static long Start(InsiderHoldingBalance later) =>
        later.Opening is { } opening and not 0 ? opening : later.Shares;

    private static bool IsAt(InsiderHoldingBalance balance, long shares) =>
        balance.Shares != 0 && InsiderHoldings.Agrees(balance.Shares, shares);

    private static bool WordsAgree(InsiderHoldingBalance omitted, InsiderHoldingBalance later) =>
        AnyAlike(Names(omitted), Names(later))
        || (
            omitted.NotedVehicle != null
            && !omitted.IsUnnamed
            && InsiderNotedVehicle.SayHolds(later.Notes, omitted.NotedVehicle)
        )
        || (
            omitted.IsUnnamed
            && later.NotedVehicle != null
            && InsiderNotedVehicle.SayHolds(omitted.Notes, later.NotedVehicle)
        );

    private static bool AnyAlike(IEnumerable<string> left, IEnumerable<string> right) =>
        left.Any(name => right.Any(other => InsiderVehicleNames.Alike(name, other)));

    private static IEnumerable<string> Names(InsiderHoldingBalance balance) =>
        balance.NotedHolders.Count > 0 ? balance.NotedHolders
        : balance.NotedVehicle != null ? [InsiderVehicleNames.Base(balance.NotedVehicle)]
        : [];

    private static string Words(InsiderHoldingBalance balance) =>
        string.Join(
            ' ',
            balance.Notes.SelectMany(note =>
                note.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            )
        );

    private static bool IsAccount(InsiderHoldingBalance balance) =>
        Account()
            .IsMatch(InsiderHolderNames.Normalize(InsiderNoteText.WithoutAliases(Words(balance))));

    [GeneratedRegex(@"\b(?:IRAS?|401 ?K)\b")]
    private static partial Regex Account();
}
