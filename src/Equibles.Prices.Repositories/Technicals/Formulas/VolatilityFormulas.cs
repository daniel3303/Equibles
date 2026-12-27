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

    // Historical volatility: the sample standard deviation of the `period` daily log returns ending on each day,
    // annualised over sessionsPerYear (252 for a stock market), in percent; null when a close in the window is not positive.
    public static IReadOnlyList<decimal?> HistoricalVolatility(
        IReadOnlyList<decimal> closes,
        int period,
        int sessionsPerYear = TechnicalIndicatorSeriesTraits.StockSessionsPerYear
    )
    {
        var result = SeriesMath.Nulls(closes.Count);
        var returns = new double?[closes.Count];
        for (var i = 1; i < closes.Count; i++)
        {
            if (closes[i] > 0 && closes[i - 1] > 0)
                returns[i] = Math.Log((double)(closes[i] / closes[i - 1]));
        }
        for (var i = period; i < closes.Count; i++)
        {
            var window = new double[period];
            var complete = true;
            for (var j = 0; j < period && complete; j++)
            {
                complete = returns[i - period + 1 + j] is not null;
                window[j] = returns[i - period + 1 + j] ?? 0;
            }
            if (!complete)
                continue;
            var mean = window.Average();
            var variance = window.Sum(value => (value - mean) * (value - mean)) / (period - 1);
            result[i] = (decimal)(Math.Sqrt(variance * sessionsPerYear) * 100);
        }
        return SeriesMath.Rounded(result);
    }

    // The choppiness index: 100 × log10(the period's summed true range over its high-low range) / log10(period), from
    // near 0 in a clean trend to 100 in a sideways market; null for a window without any range.
    public static IReadOnlyList<decimal?> Choppiness(TechnicalIndicatorInput bars, int period)
    {
        var result = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = period; i < bars.Closes.Count; i++)
        {
            var travelled = 0m;
            for (var j = i - period + 1; j <= i; j++)
                travelled += SeriesMath.TrueRange(bars, j);
            var range =
                SeriesMath.Highest(bars.Highs, i, period) - SeriesMath.Lowest(bars.Lows, i, period);
            if (range > 0 && travelled > 0)
                // A close outside the window's traded range can stretch the true ranges past it, never the reading past 100.
                result[i] = (decimal)
                    Math.Min(
                        100,
                        100 * Math.Log10((double)(travelled / range)) / Math.Log10(period)
                    );
        }
        return SeriesMath.Rounded(result);
    }

    // Dorsey's mass index: the EMA of the day's range over the EMA of that EMA, summed over `sumPeriod` days; a rise
    // above 27 and a fall back below 26.5 (the reversal bulge) reads as a trend about to turn.
    public static IReadOnlyList<decimal?> MassIndex(
        TechnicalIndicatorInput bars,
        int emaPeriod,
        int sumPeriod
    )
    {
        // In double: over days without any range both averages decay toward zero, where decimal would stall them.
        var range = bars.Highs.Select((high, i) => (double?)(high - bars.Lows[i])).ToList();
        var single = SeriesMath.Ema(range, emaPeriod);
        var twice = SeriesMath.Ema(single, emaPeriod);
        var ratio = single
            .Select(
                (value, i) =>
                    value is { } s && twice[i] is { } t && t > 0 ? (decimal?)(decimal)(s / t) : null
            )
            .ToList();
        var result = SeriesMath.Nulls(bars.Closes.Count);
        var run = 0;
        for (var i = 0; i < ratio.Count; i++)
        {
            run = ratio[i] == null ? 0 : run + 1;
            if (run < sumPeriod)
                continue;
            var sum = 0m;
            for (var j = i - sumPeriod + 1; j <= i; j++)
                sum += ratio[j].Value;
            result[i] = sum;
        }
        return SeriesMath.Rounded(result);
    }
}
