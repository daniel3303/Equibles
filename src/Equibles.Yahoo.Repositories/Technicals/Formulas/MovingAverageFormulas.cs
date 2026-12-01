namespace Equibles.Yahoo.Repositories.Technicals.Formulas;

internal static class MovingAverageFormulas
{
    public static IReadOnlyList<decimal?> Wma(IReadOnlyList<decimal> closes, int period) =>
        SeriesMath.Rounded(
            SeriesMath.Weighted(closes.Select(close => (decimal?)close).ToList(), period)
        );

    // Hull: the weighted average, over the root of the period, of twice the half-period weighted average minus the
    // full one. Half and root round down, as TradingView and most libraries take them.
    public static IReadOnlyList<decimal?> Hma(IReadOnlyList<decimal> closes, int period)
    {
        var values = closes.Select(close => (decimal?)close).ToList();
        var half = SeriesMath.Weighted(values, period / 2);
        var full = SeriesMath.Weighted(values, period);
        var spread = half.Select(
                (value, i) => value is { } h && full[i] is { } f ? 2 * h - f : (decimal?)null
            )
            .ToList();
        return SeriesMath.Rounded(SeriesMath.Weighted(spread, HullRoot(period)));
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

    // DEMA: twice the EMA minus the EMA of that EMA, which cancels most of the EMA's lag.
    public static IReadOnlyList<decimal?> Dema(IReadOnlyList<decimal> closes, int period)
    {
        var first = SeriesMath.Ema(closes, period);
        var second = SeriesMath.Ema(first, period);
        return SeriesMath.Rounded(Combine(first.Length, i => 2 * first[i] - second[i]));
    }

    // TEMA: three times the EMA minus three times its EMA plus the EMA of that.
    public static IReadOnlyList<decimal?> Tema(IReadOnlyList<decimal> closes, int period)
    {
        var first = SeriesMath.Ema(closes, period);
        var second = SeriesMath.Ema(first, period);
        var third = SeriesMath.Ema(second, period);
        return SeriesMath.Rounded(
            Combine(first.Length, i => 3 * first[i] - 3 * second[i] + third[i])
        );
    }

    // The triangular average: a simple average of simple averages, so the middle of the window weighs most. An odd
    // period averages (period + 1) / 2 twice; an even one period / 2 and then period / 2 + 1, as TA-Lib splits it.
    public static IReadOnlyList<decimal?> Trima(IReadOnlyList<decimal> closes, int period)
    {
        var inner = (period + 1) / 2;
        var outer = period - inner + 1;
        var averaged = SeriesMath.Average(closes.Select(close => (decimal?)close).ToList(), inner);
        return SeriesMath.Rounded(SeriesMath.Average(averaged, outer));
    }

    // Kaufman's adaptive average: each day moves toward the close by a constant between the fast and the slow EMA's,
    // set by the efficiency ratio (the period's net change over the sum of its daily changes) and squared. A window
    // without any change has no noise, so it counts as fully efficient, as TA-Lib takes it. It starts from the close
    // before its first full window.
    public static IReadOnlyList<decimal?> Kama(
        IReadOnlyList<decimal> closes,
        int period,
        int fastPeriod,
        int slowPeriod
    )
    {
        var result = SeriesMath.Nulls(closes.Count);
        if (closes.Count <= period)
            return result;
        var fast = 2m / (fastPeriod + 1);
        var slow = 2m / (slowPeriod + 1);
        var average = closes[period - 1];
        for (var i = period; i < closes.Count; i++)
        {
            var path = 0m;
            for (var j = i - period + 1; j <= i; j++)
                path += Math.Abs(closes[j] - closes[j - 1]);
            var efficiency = path == 0 ? 1m : Math.Abs(closes[i] - closes[i - period]) / path;
            var constant = efficiency * (fast - slow) + slow;
            average += constant * constant * (closes[i] - average);
            result[i] = average;
        }
        return SeriesMath.Rounded(result);
    }

    // Tillson's T3: six EMAs in a chain, combined with weights set by the volume factor so the line is smooth and
    // still close to price; the factor 0 gives a triple EMA chain and 1 the most smoothing.
    public static IReadOnlyList<decimal?> T3(
        IReadOnlyList<decimal> closes,
        int period,
        decimal volumeFactor
    )
    {
        var chain = new List<decimal?[]> { SeriesMath.Ema(closes, period) };
        for (var stage = 1; stage < 6; stage++)
            chain.Add(SeriesMath.Ema(chain[^1], period));
        var v = volumeFactor;
        var c1 = -v * v * v;
        var c2 = 3 * v * v + 3 * v * v * v;
        var c3 = -6 * v * v - 3 * v - 3 * v * v * v;
        var c4 = 1 + 3 * v + v * v * v + 3 * v * v;
        return SeriesMath.Rounded(
            Combine(
                closes.Count,
                i => c1 * chain[5][i] + c2 * chain[4][i] + c3 * chain[3][i] + c4 * chain[2][i]
            )
        );
    }

    // A value per bar from lifted nullable arithmetic: null wherever any series it reads is still filling.
    private static decimal?[] Combine(int count, Func<int, decimal?> value)
    {
        var result = SeriesMath.Nulls(count);
        for (var i = 0; i < count; i++)
            result[i] = value(i);
        return result;
    }

    // Wilder's smoothed average (an RMA, TradingView's SMMA): seeded with the simple average, then
    // (previous × (period − 1) + close) / period; RSI and ATR smooth this way.
    public static IReadOnlyList<decimal?> Smma(IReadOnlyList<decimal> closes, int period) =>
        SeriesMath.Rounded(SeriesMath.Wilder(closes, 0, period));

    // The McGinley dynamic as TradingView draws it: seeded with the EMA, then each day moves toward the close by
    // (close − previous) / (period × (close / previous)^4), so it slows when the price runs ahead of it. One step never
    // carries it past the close: after a one-day fall of about half TradingView's step overshoots below zero, and the
    // line would read a negative price. The ratio's fourth power runs in double, where an extreme ratio cannot throw.
    public static IReadOnlyList<decimal?> McGinley(IReadOnlyList<decimal> closes, int period)
    {
        var result = SeriesMath.Nulls(closes.Count);
        var seed = SeriesMath.Ema(closes, period);
        if (closes.Count < period)
            return result;
        var dynamic = seed[period - 1].Value;
        result[period - 1] = dynamic;
        for (var i = period; i < closes.Count; i++)
        {
            if (closes[i] > 0 && dynamic > 0)
            {
                var divisor = period * Math.Pow((double)closes[i] / (double)dynamic, 4);
                dynamic += (closes[i] - dynamic) * (decimal)(1 / Math.Max(1, divisor));
            }
            result[i] = dynamic;
        }
        return SeriesMath.Rounded(result);
    }
}
