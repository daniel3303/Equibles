namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>A replaced number, with the dates and the numbers after it that <see cref="LateCusipRule"/> needs.</summary>
/// <param name="Chain">The numbers after it, in the order they start.</param>
public sealed record LateCusipCandidate(
    string Cusip,
    DateOnly LastSettledOn,
    DateOnly QuarterBefore,
    DateOnly QuarterAfter,
    IReadOnlyList<ChainedCusip> Chain
);
