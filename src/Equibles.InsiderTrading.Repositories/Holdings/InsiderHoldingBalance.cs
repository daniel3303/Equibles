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

    /// <summary>The holder the nature of ownership names; empty for a direct balance.</summary>
    public string Vehicle { get; init; } = "";

    /// <summary>The notes its own rows cite, by id.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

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
    /// The vehicle a balance that only points at the footnotes belongs to, as
    /// <see cref="InsiderNotedVehicles"/> tells this person's apart; null for any other.
    /// </summary>
    public string NotedVehicle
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
    /// name does, spaces aside, or the one entity its notes name.
    /// </summary>
    public InsiderHoldingLane Lane => _lane ??= new(Owner, ShareClass, IsDirect, Name());

    // Kept until the holder changes, since naming a lane reads its notes.
    private InsiderHoldingLane? _lane;

    private string Name()
    {
        if (Holder != null)
            return "=" + Holder;
        if (IsDirect)
            return "";
        if (NotedVehicle != null)
            return NotedVehicle;
        if (Vehicle.Length > 0)
            return Vehicle.Replace(" ", "");
        var stated = Notes.SelectMany(InsiderHoldingNotes.StatedEntities).ToHashSet();
        if (stated.Count == 1)
            return stated.Single().Replace(" ", "");
        return "";
    }
}
