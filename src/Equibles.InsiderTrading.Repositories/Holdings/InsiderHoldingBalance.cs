using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>One closing balance of common shares in one filing, on the quarter's share basis.</summary>
internal sealed class InsiderHoldingBalance
{
    /// <summary>The position of its filing among the issuer's, oldest first.</summary>
    public int Filing { get; init; }

    /// <summary>The reporting person the row is stored under.</summary>
    public string Owner { get; init; }

    /// <summary>Every reporting person of the filing.</summary>
    public IReadOnlySet<string> Signers { get; init; }

    public InsiderTransaction Closing { get; init; }
    public IReadOnlyList<InsiderTransaction> Rows { get; init; }
    public long Shares { get; init; }

    /// <summary>The balance the first trade started from; null when the rows only state a holding.</summary>
    public long? Opening { get; init; }

    /// <summary>The holder the nature of ownership names; empty for a direct balance.</summary>
    public string Vehicle { get; init; } = "";

    /// <summary>The notes its own rows cite, by id.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>The CIK of the proven record holder; null when the filing proves none.</summary>
    public string Holder { get; set; }

    public bool IsDirect => Closing.OwnershipNature == OwnershipNature.Direct;
    public bool IsJoint => Signers.Count > 1;

    /// <summary>
    /// What a later filing by the same person restates: the direct balance, or one vehicle as
    /// stated, whatever spaces a filer leaves out. Every balance known by its notes alone shares one,
    /// since a note's wording changes.
    /// </summary>
    public (string Owner, bool Direct, string Vehicle) Lane =>
        (
            Owner,
            IsDirect,
            InsiderHolderNames.PointsAtNotes(Vehicle)
                ? InsiderHoldings.NotedVehicle
                : Vehicle.Replace(" ", "")
        );
}
