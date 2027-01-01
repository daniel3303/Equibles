using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A number the handover rule proves to be the main share's earlier one, with its proof.</summary>
/// <param name="NextCusip">The number it led to; null when only dates join the two symbols.</param>
public sealed record ProvenPredecessor(
    string ListedTicker,
    string Cusip,
    DateOnly? FirstSettledOn,
    DateOnly? LastSettledOn,
    CusipHandoverProof Proof,
    string ProofSource,
    string NextCusip
)
{
    /// <summary>The day <see cref="NextCusip"/> took over; null when no source states it.</summary>
    public DateOnly? NextStartsOn { get; init; }

    /// <summary>The numbers that followed it, in the order they start; empty when the caller did not look.</summary>
    public IReadOnlyList<ChainedCusip> Chain { get; init; } = [];
}
