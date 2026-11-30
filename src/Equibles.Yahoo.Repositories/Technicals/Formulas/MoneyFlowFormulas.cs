namespace Equibles.Yahoo.Repositories.Technicals.Formulas;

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
        var flow = new decimal[count];
        for (var i = 0; i < count; i++)
        {
            var range = bars.Highs[i] - bars.Lows[i];
            if (range != 0)
            {
                var multiplier = (2 * bars.Closes[i] - bars.Lows[i] - bars.Highs[i]) / range;
                flow[i] = multiplier * bars.Volumes[i];
            }
        }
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
}
