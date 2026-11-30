namespace Equibles.Yahoo.Repositories.Technicals.Formulas;

internal static class OscillatorFormulas
{
    private const decimal FlatRsiSpread = 0.00000001m;

    // Wilder's RSI, unrounded: the average gain and loss seeded with the simple average of the first `period` changes;
    // a window with no losses reads 100.
    public static decimal?[] Rsi(IReadOnlyList<decimal> closes, int period)
    {
        var count = closes.Count;
        var gains = new decimal[count];
        var losses = new decimal[count];
        for (var i = 1; i < count; i++)
        {
            var change = closes[i] - closes[i - 1];
            gains[i] = change > 0 ? change : 0;
            losses[i] = change < 0 ? -change : 0;
        }
        var averageGain = SeriesMath.Wilder(gains, 1, period);
        var averageLoss = SeriesMath.Wilder(losses, 1, period);
        var result = SeriesMath.Nulls(count);
        for (var i = period; i < count; i++)
        {
            var loss = averageLoss[i].Value;
            result[i] = loss == 0 ? 100m : 100m - 100m / (1m + averageGain[i].Value / loss);
        }
        return result;
    }

    // Stochastic RSI as TradingView draws it: %K is the stochastic of RSI over `stochPeriod`, averaged over
    // `kPeriod`, and %D averages %K over `dPeriod`. A flat RSI window reads 50, as the stochastic does; over unchanged
    // closes RSI's averages decay together and drift only in their last digits, so a spread below FlatRsiSpread is flat.
    public static IReadOnlyList<IReadOnlyList<decimal?>> StochRsi(
        IReadOnlyList<decimal> closes,
        int rsiPeriod,
        int stochPeriod,
        int kPeriod,
        int dPeriod
    )
    {
        var rsi = Rsi(closes, rsiPeriod);
        var raw = SeriesMath.Nulls(closes.Count);
        for (var i = rsiPeriod + stochPeriod - 1; i < closes.Count; i++)
        {
            decimal highest = rsi[i].Value,
                lowest = rsi[i].Value;
            for (var j = i - stochPeriod + 1; j < i; j++)
            {
                highest = Math.Max(highest, rsi[j].Value);
                lowest = Math.Min(lowest, rsi[j].Value);
            }
            raw[i] =
                highest - lowest < FlatRsiSpread
                    ? 50m
                    : 100m * (rsi[i].Value - lowest) / (highest - lowest);
        }
        var k = SeriesMath.Average(raw, kPeriod);
        var d = SeriesMath.Average(k, dPeriod);
        return [SeriesMath.Rounded(k), SeriesMath.Rounded(d)];
    }

    // Williams %R: −100 × (highest high − close) / (highest high − lowest low), from 0 to −100; a flat window reads
    // −50, the stochastic's 50 seen from the top.
    public static IReadOnlyList<decimal?> WilliamsR(TechnicalIndicatorInput bars, int period)
    {
        var result = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = period - 1; i < bars.Closes.Count; i++)
        {
            var highest = SeriesMath.Highest(bars.Highs, i, period);
            var lowest = SeriesMath.Lowest(bars.Lows, i, period);
            result[i] =
                highest == lowest ? -50m : -100m * (highest - bars.Closes[i]) / (highest - lowest);
        }
        return SeriesMath.Rounded(result);
    }

    // CCI: the typical price's distance from its simple average, over 0.015 × its mean absolute deviation; null for
    // a window whose typical price never moved. It works on high + low + close, which the ratio's thirds cancel from,
    // because a third repeats in decimal and leaves a flat window a deviation of rounding noise instead of 0.
    public static IReadOnlyList<decimal?> Cci(TechnicalIndicatorInput bars, int period)
    {
        var count = bars.Closes.Count;
        var typical = Enumerable
            .Range(0, count)
            .Select(i => bars.Highs[i] + bars.Lows[i] + bars.Closes[i])
            .ToArray();
        var result = SeriesMath.Nulls(count);
        for (var i = period - 1; i < count; i++)
        {
            var mean = 0m;
            for (var j = i - period + 1; j <= i; j++)
                mean += typical[j];
            mean /= period;
            var deviation = 0m;
            for (var j = i - period + 1; j <= i; j++)
                deviation += Math.Abs(typical[j] - mean);
            deviation /= period;
            var scale = 0.015m * deviation;
            if (scale != 0)
                result[i] = (typical[i] - mean) / scale;
        }
        return SeriesMath.Rounded(result);
    }

    // The close minus the close `period` sessions earlier.
    public static IReadOnlyList<decimal?> Momentum(IReadOnlyList<decimal> closes, int period)
    {
        var result = SeriesMath.Nulls(closes.Count);
        for (var i = period; i < closes.Count; i++)
            result[i] = closes[i] - closes[i - period];
        return SeriesMath.Rounded(result);
    }

    // The change from the close `period` sessions earlier, in percent; null when that close was 0.
    public static IReadOnlyList<decimal?> RateOfChange(IReadOnlyList<decimal> closes, int period)
    {
        var result = SeriesMath.Nulls(closes.Count);
        for (var i = period; i < closes.Count; i++)
        {
            if (closes[i - period] != 0)
                result[i] = 100m * (closes[i] - closes[i - period]) / closes[i - period];
        }
        return SeriesMath.Rounded(result);
    }

    // Awesome Oscillator: the fast simple average of the day's midpoint minus the slow one.
    public static IReadOnlyList<decimal?> Awesome(
        TechnicalIndicatorInput bars,
        int fastPeriod,
        int slowPeriod
    )
    {
        var median = Enumerable
            .Range(0, bars.Closes.Count)
            .Select(i => (decimal?)SeriesMath.Median(bars, i))
            .ToList();
        var fast = SeriesMath.Average(median, fastPeriod);
        var slow = SeriesMath.Average(median, slowPeriod);
        var result = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = 0; i < result.Length; i++)
        {
            if (fast[i] is { } f && slow[i] is { } s)
                result[i] = f - s;
        }
        return SeriesMath.Rounded(result);
    }

    // Ultimate Oscillator: buying pressure (the close above the lower of the low and the previous close) over the true
    // range, summed over three periods and weighted 4, 2 and 1; null when a period's true range sums to 0.
    public static IReadOnlyList<decimal?> Ultimate(
        TechnicalIndicatorInput bars,
        int fastPeriod,
        int middlePeriod,
        int slowPeriod
    )
    {
        var count = bars.Closes.Count;
        var pressure = new decimal[count];
        var range = new decimal[count];
        for (var i = 1; i < count; i++)
        {
            pressure[i] = bars.Closes[i] - Math.Min(bars.Lows[i], bars.Closes[i - 1]);
            range[i] = SeriesMath.TrueRange(bars, i);
        }
        var result = SeriesMath.Nulls(count);
        for (var i = slowPeriod; i < count; i++)
        {
            var fast = Ratio(pressure, range, i, fastPeriod);
            var middle = Ratio(pressure, range, i, middlePeriod);
            var slow = Ratio(pressure, range, i, slowPeriod);
            if (fast is { } f && middle is { } m && slow is { } s)
                result[i] = 100m * (4 * f + 2 * m + s) / 7;
        }
        return SeriesMath.Rounded(result);
    }

    // Bull Bear Power as TradingView draws it: the high minus the EMA of the close plus the low minus that EMA, with
    // Elder's bull power and bear power beside it.
    public static IReadOnlyList<IReadOnlyList<decimal?>> BullBearPower(
        TechnicalIndicatorInput bars,
        int period
    )
    {
        var ema = TechnicalIndicatorService.ComputeEma(bars.Closes, period);
        var count = bars.Closes.Count;
        var power = SeriesMath.Nulls(count);
        var bull = SeriesMath.Nulls(count);
        var bear = SeriesMath.Nulls(count);
        for (var i = 0; i < count; i++)
        {
            if (ema[i] is not { } average)
                continue;
            bull[i] = bars.Highs[i] - average;
            bear[i] = bars.Lows[i] - average;
            power[i] = bull[i] + bear[i];
        }
        return [SeriesMath.Rounded(power), SeriesMath.Rounded(bull), SeriesMath.Rounded(bear)];
    }

    private static decimal? Ratio(decimal[] numerator, decimal[] denominator, int end, int length)
    {
        decimal top = 0,
            bottom = 0;
        for (var i = end - length + 1; i <= end; i++)
        {
            top += numerator[i];
            bottom += denominator[i];
        }
        return bottom == 0 ? null : top / bottom;
    }
}
