namespace Equibles.Prices.Repositories.Technicals.Formulas;

// Measures of how far the price moves, one value per bar.
internal static class VolatilityFormulas
{
    // The true range of each day; null on the first bar, which has no previous close to gap from.
    public static IReadOnlyList<decimal?> TrueRange(TechnicalIndicatorInput bars)
    {
        var result = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = 1; i < result.Length; i++)
            result[i] = SeriesMath.TrueRange(bars, i);
        return SeriesMath.Rounded(result);
    }

    // ATR as a percent of the close. It divides the ATR column itself, so the two agree in one table.
    public static IReadOnlyList<decimal?> NormalizedAtr(TechnicalIndicatorInput bars, int period)
    {
        var atr = TechnicalIndicatorService.ComputeAtr(bars.Highs, bars.Lows, bars.Closes, period);
        var result = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = 0; i < result.Length; i++)
        {
            if (atr[i] is { } range && bars.Closes[i] != 0)
                result[i] = 100m * range / bars.Closes[i];
        }
        return SeriesMath.Rounded(result);
    }

    // The population standard deviation of the close over the period, as Bollinger Bands measure it: squared
    // distances from the mean, so a flat window reads exactly 0.
    public static IReadOnlyList<decimal?> StandardDeviation(
        IReadOnlyList<decimal> closes,
        int period
    )
    {
        var result = SeriesMath.Nulls(closes.Count);
        for (var i = period - 1; i < closes.Count; i++)
        {
            var mean = 0m;
            for (var j = i - period + 1; j <= i; j++)
                mean += closes[j];
            mean /= period;
            var squares = 0m;
            for (var j = i - period + 1; j <= i; j++)
                squares += (closes[j] - mean) * (closes[j] - mean);
            result[i] = (decimal)Math.Sqrt((double)(squares / period));
        }
        return SeriesMath.Rounded(result);
    }
}
