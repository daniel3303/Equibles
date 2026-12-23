namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What the 13F filers of a number say about its change to the next one.</summary>
/// <param name="Figures">The pair of quarter-ends the change is judged on; null when nothing follows the number, so no holder can be followed.</param>
/// <param name="IsRatioExplained">A split, or a receipt's title, states the ratio of the figures.</param>
public sealed record UnrecordedHolders(
    HolderContinuityFigures Figures,
    bool AreHeldTogether = false,
    bool IsUsedLate = false,
    bool IsRatioExplained = false
);
