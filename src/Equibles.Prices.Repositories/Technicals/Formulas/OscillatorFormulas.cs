namespace Equibles.Prices.Repositories.Technicals.Formulas;

internal static class OscillatorFormulas
{
    // Wilder's RSI, unrounded: the average gain and loss seeded with the simple average of the first `period` changes;
    // a window with no losses reads 100. An unchanged value shrinks both averages by the same factor, which leaves RSI
    // where it was, so the shrinking waits for the next change: over a long flat run the two averages would otherwise
    // fall below decimal's smallest step on different days and flip RSI to 0 or 100.
    public static decimal?[] Rsi(IReadOnlyList<decimal> closes, int period)
    {
        var result = SeriesMath.Nulls(closes.Count);
        if (closes.Count <= period)
            return result;
        decimal gain = 0,
            loss = 0;
        for (var i = 1; i <= period; i++)
        {
            var change = closes[i] - closes[i - 1];
            gain += Math.Max(change, 0);
            loss += Math.Max(-change, 0);
        }
        gain /= period;
        loss /= period;
        result[period] = Strength(gain, loss);
        var keep = (period - 1m) / period;
        var shrink = 1m;
        for (var i = period + 1; i < closes.Count; i++)
        {
            var change = closes[i] - closes[i - 1];
            if (change == 0)
            {
                shrink *= keep;
                result[i] = result[i - 1];
                continue;
            }
            gain = (gain * shrink * (period - 1) + Math.Max(change, 0)) / period;
            loss = (loss * shrink * (period - 1) + Math.Max(-change, 0)) / period;
            shrink = 1m;
            result[i] = Strength(gain, loss);
        }
        return result;
    }

    // 100 − 100 / (1 + gain / loss), written so it cannot overflow: after a long flat run the loss can sit a few steps
    // above zero while a jump makes the gain large, and their ratio passes decimal's largest value.
    private static decimal Strength(decimal gain, decimal loss) =>
        loss == 0 ? 100m : 100m * gain / (gain + loss);

    // Stochastic RSI as TradingView draws it: %K is the stochastic of RSI over `stochPeriod`, averaged over
    // `kPeriod`, and %D averages %K over `dPeriod`. A flat RSI window reads 50, as the stochastic does.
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
            raw[i] = highest == lowest ? 50m : 100m * (rsi[i].Value - lowest) / (highest - lowest);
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
                highest == lowest
                    ? -50m
                    : -100m
                        * (highest - SeriesMath.CloseWithin(bars, i, lowest, highest))
                        / (highest - lowest);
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
    public static IReadOnlyList<decimal?> RateOfChange(IReadOnlyList<decimal> closes, int period) =>
        SeriesMath.Rounded(SeriesMath.PercentChange(closes, period));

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
            var floor = Math.Min(bars.Lows[i], bars.Closes[i - 1]);
            range[i] = SeriesMath.TrueRange(bars, i);
            pressure[i] = SeriesMath.CloseWithin(bars, i, floor, floor + range[i]) - floor;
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

    // Chande's momentum oscillator: the period's up moves minus its down moves over their sum, from −100 to 100; a
    // window without any change reads 0.
    public static IReadOnlyList<decimal?> Cmo(IReadOnlyList<decimal> closes, int period)
    {
        var result = SeriesMath.Nulls(closes.Count);
        for (var i = period; i < closes.Count; i++)
        {
            decimal up = 0,
                down = 0;
            for (var j = i - period + 1; j <= i; j++)
            {
                var change = closes[j] - closes[j - 1];
                up += Math.Max(change, 0);
                down += Math.Max(-change, 0);
            }
            result[i] = up + down == 0 ? 0m : 100m * (up - down) / (up + down);
        }
        return SeriesMath.Rounded(result);
    }

    // Connors RSI as TradingView draws it: the mean of RSI of the close, RSI of the up/down streak (days in a row the
    // close rose, as a positive count, or fell, as a negative one, 0 on an unchanged close), and the percent of the
    // previous `rankPeriod` one-day changes at or below today's.
    public static IReadOnlyList<decimal?> ConnorsRsi(
        IReadOnlyList<decimal> closes,
        int rsiPeriod,
        int streakPeriod,
        int rankPeriod
    )
    {
        var count = closes.Count;
        var streak = new decimal[count];
        for (var i = 1; i < count; i++)
        {
            streak[i] =
                closes[i] == closes[i - 1] ? 0
                : closes[i] > closes[i - 1] ? Math.Max(streak[i - 1], 0) + 1
                : Math.Min(streak[i - 1], 0) - 1;
        }
        var rsi = Rsi(closes, rsiPeriod);
        var streakRsi = Rsi(streak, streakPeriod);
        var change = SeriesMath.PercentChange(closes, 1);
        var result = SeriesMath.Nulls(count);
        for (var i = rankPeriod + 1; i < count; i++)
        {
            if (
                rsi[i] is not { } price
                || streakRsi[i] is not { } run
                || change[i] is not { } today
            )
                continue;
            var atOrBelow = 0;
            var complete = true;
            for (var j = i - rankPeriod; j < i && complete; j++)
            {
                complete = change[j] != null;
                if (change[j] <= today)
                    atOrBelow++;
            }
            if (complete)
                result[i] = (price + run + 100m * atOrBelow / rankPeriod) / 3;
        }
        return SeriesMath.Rounded(result);
    }

    // Balance of power: the close's distance from the open over the day's range, from −1 to 1; a day without a range
    // reads 0, as TA-Lib takes it.
    public static IReadOnlyList<decimal?> BalanceOfPower(TechnicalIndicatorInput bars)
    {
        var result = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = 0; i < result.Length; i++)
        {
            var range = bars.Highs[i] - bars.Lows[i];
            result[i] =
                range == 0
                    ? 0m
                    : (
                        SeriesMath.CloseWithin(bars, i, bars.Lows[i], bars.Highs[i]) - bars.Opens[i]
                    ) / range;
        }
        return SeriesMath.Rounded(result);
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

    // Ehlers' Fisher transform as TradingView draws it: where the day's midpoint sits in the period's midpoint range,
    // smoothed (0.66 of it plus 0.67 of the day before, set to ±0.999 past ±0.99) and passed through the Fisher transform,
    // which is half smoothed again; the trigger is the day before's value. A flat range counts as its middle.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Fisher(
        TechnicalIndicatorInput bars,
        int period
    )
    {
        var count = bars.Closes.Count;
        var median = Enumerable.Range(0, count).Select(i => SeriesMath.Median(bars, i)).ToList();
        var fisher = SeriesMath.Nulls(count);
        var trigger = SeriesMath.Nulls(count);
        double value = 0,
            transform = 0;
        for (var i = period - 1; i < count; i++)
        {
            var highest = SeriesMath.Highest(median, i, period);
            var lowest = SeriesMath.Lowest(median, i, period);
            var position =
                highest == lowest ? 0 : (double)((median[i] - lowest) / (highest - lowest)) - 0.5;
            value = 0.66 * position + 0.67 * value;
            value =
                value > 0.99 ? 0.999
                : value < -0.99 ? -0.999
                : value;
            var previous = transform;
            transform = 0.5 * Math.Log((1 + value) / (1 - value)) + 0.5 * transform;
            fisher[i] = (decimal)transform;
            if (i >= period)
                trigger[i] = (decimal)previous;
        }
        return [SeriesMath.Rounded(fisher), SeriesMath.Rounded(trigger)];
    }
}
