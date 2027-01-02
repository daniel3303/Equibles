namespace Equibles.InsiderTrading.Repositories.Holdings.Models;

/// <summary>Insiders' common shares in one issuer, each holding counted once.</summary>
/// <param name="Shares">The total with only the proven repeats removed.</param>
/// <param name="LowestShares">
/// The total if every suspected repeat were one: equal to <paramref name="Shares"/> when nothing in
/// the filings suggests a holding is still counted twice.
/// </param>
public sealed record InsiderHoldingsCount(long Shares, long LowestShares)
{
    /// <summary>
    /// Balances of these filings read by day although the form lists them otherwise and closes
    /// elsewhere, with no proof for either order. For our own count, never shown.
    /// </summary>
    public int UndecidedOrders { get; init; }

    /// <summary>
    /// Counted balances that another named vehicle of the same filing starts from, so one of the two
    /// names may be wrong: a reader that leaves the notes aside counts them once. For our own count,
    /// never shown.
    /// </summary>
    public int ContestedBalances { get; init; }

    // A float this much larger under one reading than under the other is two different figures.
    private const decimal MaximumFloatSpread = 0.05m;

    /// <summary>
    /// Whether the unproven repeats move the free float by more than a twentieth of its smallest
    /// value. Measured on the float because a dispute that is small against every share can be most
    /// of a small float.
    /// </summary>
    public bool LeavesFloatOpen(long sharesOutstanding) =>
        Shares - LowestShares > MaximumFloatSpread * (sharesOutstanding - Shares)
        && Shares != LowestShares;
}
