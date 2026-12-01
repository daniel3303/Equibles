namespace Equibles.Prices.Repositories.Technicals.Formulas;

internal static class MoneyFlowFormulas
{
    // Money Flow Index: the typical price times volume, counted as inflow on a day the typical price rose and outflow
    // on a day it fell, then 100 − 100 / (1 + inflow / outflow) over the period; a window with no outflow reads 100,
    // as RSI does.
    public static IReadOnlyList<decimal?> Mfi(TechnicalIndicatorInput bars, int period)
    {
        var count = bars.Closes.Count;
        var inflow = new decimal[count];
        var outflow = new decimal[count];
        for (var i = 1; i < count; i++)
        {
            var typical = SeriesMath.Typical(bars, i);
            var previous = SeriesMath.Typical(bars, i - 1);
            if (typical > previous)
                inflow[i] = typical * bars.Volumes[i];
            else if (typical < previous)
                outflow[i] = typical * bars.Volumes[i];
        }
        var result = SeriesMath.Nulls(count);
        for (var i = period; i < count; i++)
        {
            decimal up = 0,
                down = 0;
            for (var j = i - period + 1; j <= i; j++)
            {
                up += inflow[j];
                down += outflow[j];
            }
            result[i] = down == 0 ? 100m : 100m - 100m / (1m + up / down);
        }
        return SeriesMath.Rounded(result);
    }

    // Chaikin Money Flow: each day's volume weighted by where the close sits in its range, from −1 at the low to +1
    // at the high (0 for a day with no range), summed and divided by the volume; null for a window with no volume.
    public static IReadOnlyList<decimal?> Cmf(TechnicalIndicatorInput bars, int period)
    {
        var count = bars.Closes.Count;
        var flow = MoneyFlowVolume(bars);
        var result = SeriesMath.Nulls(count);
        for (var i = period - 1; i < count; i++)
        {
            decimal weighted = 0,
                volume = 0;
            for (var j = i - period + 1; j <= i; j++)
            {
                weighted += flow[j];
                volume += bars.Volumes[j];
            }
            if (volume != 0)
                result[i] = weighted / volume;
        }
        return SeriesMath.Rounded(result);
    }

    // The accumulation/distribution line: a running total of each day's money flow volume, the volume weighted as
    // Chaikin Money Flow weighs it, counted from the first bar.
    public static IReadOnlyList<decimal?> Adl(TechnicalIndicatorInput bars) =>
        SeriesMath.Rounded(
            RunningTotal(MoneyFlowVolume(bars)).Select(value => (decimal?)value).ToArray()
        );

    // The Chaikin oscillator: the fast EMA of the accumulation/distribution line minus the slow one. Both EMAs move
    // by the same amount when the line's starting level moves, so the difference does not depend on where it starts.
    public static IReadOnlyList<decimal?> ChaikinOscillator(
        TechnicalIndicatorInput bars,
        int fastPeriod,
        int slowPeriod
    )
    {
        var line = RunningTotal(MoneyFlowVolume(bars));
        var fast = SeriesMath.Ema(line, fastPeriod);
        var slow = SeriesMath.Ema(line, slowPeriod);
        return SeriesMath.Rounded(fast.Select((value, i) => value - slow[i]).ToArray());
    }

    // The day's volume over the average volume of the `period` sessions before it; null when they traded nothing.
    public static IReadOnlyList<decimal?> RelativeVolume(TechnicalIndicatorInput bars, int period)
    {
        var result = SeriesMath.Nulls(bars.Volumes.Count);
        for (var i = period; i < result.Length; i++)
        {
            var total = 0m;
            for (var j = i - period; j < i; j++)
                total += bars.Volumes[j];
            if (total != 0)
                result[i] = period * (decimal)bars.Volumes[i] / total;
        }
        return SeriesMath.Rounded(result);
    }

    // Each day's volume times where the close sits in its range, from −1 at the low to +1 at the high; 0 for a day
    // without a range.
    private static decimal[] MoneyFlowVolume(TechnicalIndicatorInput bars)
    {
        var flow = new decimal[bars.Closes.Count];
        for (var i = 0; i < flow.Length; i++)
        {
            var range = bars.Highs[i] - bars.Lows[i];
            if (range != 0)
            {
                var multiplier = (2 * bars.Closes[i] - bars.Lows[i] - bars.Highs[i]) / range;
                flow[i] = multiplier * bars.Volumes[i];
            }
        }
        return flow;
    }

    private static decimal[] RunningTotal(decimal[] values)
    {
        var total = new decimal[values.Length];
        for (var i = 0; i < values.Length; i++)
            total[i] = (i == 0 ? 0 : total[i - 1]) + values[i];
        return total;
    }
}
