namespace Equibles.Prices.Repositories.Technicals;

// One indicator's bars, oldest first and index-aligned.
public sealed record TechnicalIndicatorInput(
    List<decimal> Opens,
    List<decimal> Highs,
    List<decimal> Lows,
    List<decimal> Closes,
    List<long> Volumes
);
