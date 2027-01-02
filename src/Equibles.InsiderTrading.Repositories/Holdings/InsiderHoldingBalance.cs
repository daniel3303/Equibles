using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>One closing balance of common shares in one filing, on the quarter's share basis.</summary>
internal sealed class InsiderHoldingBalance
{
    /// <summary>The position of its filing among the issuer's, oldest first.</summary>
    public int Filing { get; init; }

    /// <summary>The reporting person the row is stored under.</summary>
    public string Owner { get; init; }

    public string OwnerName { get; init; }

    /// <summary>Every reporting person of the filing.</summary>
    public IReadOnlySet<string> Signers { get; init; }

    public InsiderTransaction Closing { get; init; }
    public IReadOnlyList<InsiderTransaction> Rows { get; init; }
    public long Shares { get; init; }

    /// <summary>The balance the first trade started from; null when the rows only state a holding.</summary>
    public long? Opening { get; init; }

    /// <summary>The share class its title states where the issuer has several; else empty.</summary>
    public string ShareClass { get; init; } = "";

    /// <summary>The share class its title states, whether or not the issuer has several.</summary>
    public string Designation { get; init; } = "";

    /// <summary>The holder the nature of ownership names; empty for a direct balance.</summary>
    public string Vehicle { get; init; } = "";

    /// <summary>The notes its own rows cite, by id.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>The notes every row it ran through cites on its holder.</summary>
    public IReadOnlyList<string> RowNotes { get; init; } = [];

    /// <summary>Every note its filing keeps.</summary>
    public IReadOnlyCollection<string> FilingNotes { get; init; } = [];

    /// <summary>Whether the nature of ownership only points at the footnotes.</summary>
    public bool PointsAtNotes { get; init; }

    /// <summary>
    /// The one vehicle the notes of a balance that only points at them name exactly; else null.
    /// </summary>
    public string NotedVehicle { get; init; }

    /// <summary>
    /// The closing of another named vehicle in the same filing that this balance starts from, so that
    /// one of the two may be misnamed and the earlier balance gone. A doubt only; else null.
    /// </summary>
    public InsiderTransaction MayContinue { get; init; }

    /// <summary>A footnote-only row it ran through names nobody exactly, whatever the others name.</summary>
    public bool HasUnnamedRow { get; init; }

    /// <summary>Every holder those notes word, exactly or not: they prove none.</summary>
    public IReadOnlySet<string> NotedHolders { get; init; } = new HashSet<string>();

    /// <summary>The notes name the reporting person itself, whose shares are held directly.</summary>
    public bool NotesNameOwner { get; init; }

    /// <summary>The CIK of the proven record holder; null when the filing proves none.</summary>
    public string Holder
    {
        get;
        set
        {
            field = value;
            _lane = null;
        }
    }

    /// <summary>
    /// Shares of an omitted balance that the same person's later filings could hold under another
    /// name, without proof that they do.
    /// </summary>
    public long SharesInDoubt { get; set; }

    /// <summary>
    /// Shares its own notes put under a 13F filer's management, which that filer may report as well.
    /// </summary>
    public long SharesManaged { get; set; }

    public bool IsDirect => Closing.OwnershipNature == OwnershipNature.Direct;
    public bool IsJoint => Signers.Count > 1;

    /// <summary>
    /// What a later filing by the same person restates: one class held directly or through one
    /// vehicle. A proven holder names the vehicle however the filing words it; otherwise its stated
    /// name does, spaces aside, or the one vehicle its notes name.
    /// </summary>
    public InsiderHoldingLane Lane =>
        _lane ??= IsOwnersOwn
            ? new(Owner, ShareClass, true, "=" + Owner)
            : new(Owner, ShareClass, IsDirect, Name());

    /// <summary>Whether its notes alone say whose it is: no proven holder, only a wording.</summary>
    public bool IsNotedOnly => PointsAtNotes && Holder == null;

    /// <summary>A footnote-only balance whose note names the reporting person itself.</summary>
    public bool IsOwnersOwn => IsNotedOnly && NotesNameOwner;

    /// <summary>Whether the balance shares the lane of all a person's unnamed vehicles.</summary>
    public bool IsUnnamed => Lane is { IsDirect: false, Vehicle: UnnamedVehicle };

    // Kept until the holder changes, since naming a lane reads its notes.
    private InsiderHoldingLane? _lane;

    private string Name()
    {
        if (Holder != null)
            return "=" + Holder;
        if (IsDirect)
            return "";
        if (PointsAtNotes)
            return NotedVehicle?.Replace(" ", "") ?? UnnamedVehicle;
        if (Vehicle.Length > 0)
            return Vehicle.Replace(" ", "");
        var stated = Notes.SelectMany(InsiderHoldingNotes.StatedEntities).ToHashSet();
        return stated.Count == 1 ? stated.Single().Replace(" ", "") : "";
    }

    // Balances whose notes name no vehicle exactly share one lane: a newer filing's replace them.
    private const string UnnamedVehicle = "NOTE";
}
