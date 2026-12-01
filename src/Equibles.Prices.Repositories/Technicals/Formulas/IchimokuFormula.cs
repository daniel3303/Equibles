namespace Equibles.Prices.Repositories.Technicals.Formulas;

internal static class IchimokuFormula
{
    // Conversion and base lines are midpoints of the high-low range over their periods. Span A (their average) and
    // Span B (the midpoint over the longest period) are drawn displacement − 1 sessions after the day they are
    // computed on, as TradingView draws them, so every value still reads only its own day and earlier ones. The
    // lagging span is left out: on each day it would show a later day's close.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Compute(
        TechnicalIndicatorInput bars,
        int conversionPeriod,
        int basePeriod,
        int spanBPeriod,
        int displacement
    )
    {
        var count = bars.Closes.Count;
        var conversion = Midpoints(bars, conversionPeriod);
        var baseLine = Midpoints(bars, basePeriod);
        var spanBSource = Midpoints(bars, spanBPeriod);
        var shift = displacement - 1;
        var spanA = SeriesMath.Nulls(count);
        var spanB = SeriesMath.Nulls(count);
        for (var i = shift; i < count; i++)
        {
            var source = i - shift;
            if (conversion[source] is { } c && baseLine[source] is { } b)
                spanA[i] = (c + b) / 2;
            spanB[i] = spanBSource[source];
        }
        return
        [
            SeriesMath.Rounded(conversion),
            SeriesMath.Rounded(baseLine),
            SeriesMath.Rounded(spanA),
            SeriesMath.Rounded(spanB),
        ];
    }

    private static decimal?[] Midpoints(TechnicalIndicatorInput bars, int period)
    {
        var result = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = period - 1; i < bars.Closes.Count; i++)
        {
            result[i] =
                (
                    SeriesMath.Highest(bars.Highs, i, period)
                    + SeriesMath.Lowest(bars.Lows, i, period)
                ) / 2;
        }
        return result;
    }
}
