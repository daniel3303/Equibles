namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What the 13F filers of a number say about its change to the next one.</summary>
/// <param name="Figures">Null when nothing follows the number, so no holder can be followed.</param>
/// <param name="IsRatioExplained">A split, or a receipt's title, states the ratio of the figures.</param>
public sealed record UnrecordedHolders(
    HolderContinuityFigures Figures,
    bool IsUsedLate = false,
    bool AreHeldTogether = false,
    bool IsRatioExplained = false
);
