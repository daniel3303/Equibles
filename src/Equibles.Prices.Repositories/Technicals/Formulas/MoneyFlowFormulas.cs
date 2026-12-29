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
                var close = SeriesMath.CloseWithin(bars, i, bars.Lows[i], bars.Highs[i]);
                var multiplier = (2 * close - bars.Lows[i] - bars.Highs[i]) / range;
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

    // Elder's force index: the EMA of each day's change in the close times its volume.
    public static IReadOnlyList<decimal?> ForceIndex(TechnicalIndicatorInput bars, int period)
    {
        var force = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = 1; i < force.Length; i++)
            force[i] = (bars.Closes[i] - bars.Closes[i - 1]) * bars.Volumes[i];
        return SeriesMath.Rounded(SeriesMath.Ema(force, period));
    }

    // Arms' ease of movement as StockCharts scales it: the move in the day's midpoint over the box ratio (volume in
    // hundreds of millions over the day's range), averaged over the period; null on a day without volume, 0 on a day
    // without a range.
    public static IReadOnlyList<decimal?> EaseOfMovement(TechnicalIndicatorInput bars, int period)
    {
        var ease = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = 1; i < ease.Length; i++)
        {
            if (bars.Volumes[i] == 0)
                continue;
            var distance =
                (bars.Highs[i] + bars.Lows[i] - bars.Highs[i - 1] - bars.Lows[i - 1]) / 2;
            ease[i] = distance * (bars.Highs[i] - bars.Lows[i]) * 100_000_000m / bars.Volumes[i];
        }
        return SeriesMath.Rounded(SeriesMath.Average(ease, period));
    }

    // The price volume trend: a running total of each day's volume times its percent change in the close, as a
    // fraction, counted from the first bar.
    public static IReadOnlyList<decimal?> Pvt(TechnicalIndicatorInput bars)
    {
        var total = SeriesMath.Nulls(bars.Closes.Count);
        var running = 0m;
        for (var i = 0; i < total.Length; i++)
        {
            if (i > 0 && bars.Closes[i - 1] != 0)
                running +=
                    bars.Volumes[i] * (bars.Closes[i] - bars.Closes[i - 1]) / bars.Closes[i - 1];
            total[i] = running;
        }
        return SeriesMath.Rounded(total);
    }

    // The volume oscillator as TradingView draws it: the fast EMA of volume minus the slow one, as a percent of the
    // slow one; null when the slow one is 0. The averages run in double, so a long run of days without volume reads
    // -100 rather than a ratio of two averages stalled near zero.
    public static IReadOnlyList<decimal?> VolumeOscillator(
        TechnicalIndicatorInput bars,
        int fastPeriod,
        int slowPeriod
    )
    {
        var volumes = bars.Volumes.Select(volume => (double?)volume).ToList();
        var fast = SeriesMath.Ema(volumes, fastPeriod);
        var slow = SeriesMath.Ema(volumes, slowPeriod);
        var result = SeriesMath.Nulls(bars.Volumes.Count);
        for (var i = 0; i < result.Length; i++)
        {
            if (fast[i] is { } f && slow[i] is { } s && s > 0)
                result[i] = (decimal)(100 * (f - s) / s);
        }
        return SeriesMath.Rounded(result);
    }
}
