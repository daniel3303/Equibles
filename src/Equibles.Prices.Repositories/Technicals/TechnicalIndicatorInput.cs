namespace Equibles.Prices.Repositories.Technicals;

// One indicator's bars, oldest first and index-aligned. SessionsPerYear annualises a daily figure: 252 for a stock
// market, 365 for one that trades every day. An open is null where it was withheld.
public sealed record TechnicalIndicatorInput(
    List<decimal?> Opens,
    List<decimal> Highs,
    List<decimal> Lows,
    List<decimal> Closes,
    List<long> Volumes
)
{
    public int SessionsPerYear { get; init; } = TechnicalIndicatorSeriesTraits.StockSessionsPerYear;
}
