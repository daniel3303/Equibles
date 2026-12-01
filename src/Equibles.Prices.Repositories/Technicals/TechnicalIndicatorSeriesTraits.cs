namespace Equibles.Prices.Repositories.Technicals;

// What the calculator needs to know about a series besides its bars. The formulas round to four decimals, so a series
// quoted to more (a coin priced below a cent, a forex rate) states its PriceDecimals and is computed on prices scaled to
// two decimals past its own, then scaled back; VolumeDecimals is how many decimals its volumes carry. A stock series
// is computed as stored.
public sealed record TechnicalIndicatorSeriesTraits(
    int? PriceDecimals = null,
    int VolumeDecimals = 0,
    int SessionsPerYear = TechnicalIndicatorSeriesTraits.StockSessionsPerYear
)
{
    public const int StockSessionsPerYear = 252;

    // The formulas' own rounding, and the precision a column without fixed decimals is computed to.
    public const int FormulaDecimals = 4;

    public static TechnicalIndicatorSeriesTraits Stock { get; } = new();

    // The power of ten prices are multiplied by before the formulas run (a column that divides by volume may need more),
    // and that multiplier: 1 for a series quoted to two decimals or fewer.
    public int PriceExponent =>
        PriceDecimals is { } decimals ? Math.Max(0, decimals + 2 - FormulaDecimals) : 0;

    public decimal PriceScale =>
        Enumerable.Repeat(10m, PriceExponent).Aggregate(1m, (x, y) => x * y);
}
