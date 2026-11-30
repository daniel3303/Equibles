namespace Equibles.Yahoo.Repositories.Technicals.Formulas;

internal static class MovingAverageFormulas
{
    public static IReadOnlyList<decimal?> Wma(IReadOnlyList<decimal> closes, int period) =>
        SeriesMath.Rounded(Weighted(closes.Select(close => (decimal?)close).ToList(), period));

    // Hull: the weighted average, over the root of the period, of twice the half-period weighted average minus the
    // full one. Half and root round down, as TradingView and most libraries take them.
    public static IReadOnlyList<decimal?> Hma(IReadOnlyList<decimal> closes, int period)
    {
        var values = closes.Select(close => (decimal?)close).ToList();
        var half = Weighted(values, period / 2);
        var full = Weighted(values, period);
        var spread = half.Select(
                (value, i) => value is { } h && full[i] is { } f ? 2 * h - f : (decimal?)null
            )
            .ToList();
        return SeriesMath.Rounded(Weighted(spread, HullRoot(period)));
    }

    public static int HullRoot(int period) => (int)Math.Sqrt(period);

    // The closes weighted by each day's volume; null for a window that traded no shares.
    public static IReadOnlyList<decimal?> Vwma(TechnicalIndicatorInput bars, int period)
    {
        var result = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = period - 1; i < bars.Closes.Count; i++)
        {
            decimal weighted = 0,
                volume = 0;
            for (var j = i - period + 1; j <= i; j++)
            {
                weighted += bars.Closes[j] * bars.Volumes[j];
                volume += bars.Volumes[j];
            }
            if (volume != 0)
                result[i] = weighted / volume;
        }
        return SeriesMath.Rounded(result);
    }

    // Linear weights 1 to period, the newest value weighted most; null until `period` values exist in a row.
    private static decimal?[] Weighted(IReadOnlyList<decimal?> values, int period)
    {
        var result = SeriesMath.Nulls(values.Count);
        var divisor = period * (period + 1m) / 2;
        var run = 0;
        for (var i = 0; i < values.Count; i++)
        {
            run = values[i] == null ? 0 : run + 1;
            if (run < period)
                continue;
            var sum = 0m;
            for (var weight = 1; weight <= period; weight++)
                sum += weight * values[i - period + weight].Value;
            result[i] = sum / divisor;
        }
        return result;
    }
}
