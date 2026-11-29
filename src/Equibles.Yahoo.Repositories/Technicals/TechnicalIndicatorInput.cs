namespace Equibles.Yahoo.Repositories.Technicals;

// One indicator's bars, oldest first and index-aligned.
public sealed record TechnicalIndicatorInput(
    List<decimal> Highs,
    List<decimal> Lows,
    List<decimal> Closes,
    List<long> Volumes
);
