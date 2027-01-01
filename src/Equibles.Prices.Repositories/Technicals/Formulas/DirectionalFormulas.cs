namespace Equibles.Prices.Repositories.Technicals.Formulas;

internal static class DirectionalFormulas
{
    // Wilder's directional movement: +DM and −DM from each day's move beyond the previous high or low, the true
    // range between traded prices, all three smoothed from the second bar; +DI and −DI are the smoothed moves as a share of the smoothed
    // range, and ADX smooths |+DI − −DI| / (+DI + −DI). A window with no range reads 0, not a division by zero.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Adx(
        TechnicalIndicatorInput bars,
        int period
    )
    {
        var count = bars.Closes.Count;
        var plusMove = new decimal[count];
        var minusMove = new decimal[count];
        var range = new decimal[count];
        for (var i = 1; i < count; i++)
        {
            var up = bars.Highs[i] - bars.Highs[i - 1];
            var down = bars.Lows[i - 1] - bars.Lows[i];
            plusMove[i] = up > down && up > 0 ? up : 0;
            minusMove[i] = down > up && down > 0 ? down : 0;
            range[i] = SeriesMath.TradedTrueRange(bars, i);
        }

        var plus = SeriesMath.Nulls(count);
        var minus = SeriesMath.Nulls(count);
        var dx = new decimal[count];
        if (count <= period)
            return [plus, minus, SeriesMath.Nulls(count)];
        decimal smoothedPlus = 0,
            smoothedMinus = 0,
            smoothedRange = 0;
        for (var i = 1; i <= period; i++)
        {
            smoothedPlus += plusMove[i];
            smoothedMinus += minusMove[i];
            smoothedRange += range[i];
        }
        smoothedPlus /= period;
        smoothedMinus /= period;
        smoothedRange /= period;
        // A day without any range has no move either, so Wilder's smoothing would shrink all three alike and leave
        // +DI and −DI where they were; the shrinking waits for the next day with a range, as RSI's does. Over a long
        // flat run the three would otherwise fall below decimal's smallest step on different days and read 100.
        var keep = (period - 1m) / period;
        var shrink = 1m;
        for (var i = period; i < count; i++)
        {
            if (i > period)
            {
                if (range[i] == 0)
                    shrink *= keep;
                else
                {
                    smoothedPlus = (smoothedPlus * shrink * (period - 1) + plusMove[i]) / period;
                    smoothedMinus = (smoothedMinus * shrink * (period - 1) + minusMove[i]) / period;
                    smoothedRange = (smoothedRange * shrink * (period - 1) + range[i]) / period;
                    shrink = 1m;
                }
            }
            plus[i] = smoothedRange == 0 ? 0 : 100 * smoothedPlus / smoothedRange;
            minus[i] = smoothedRange == 0 ? 0 : 100 * smoothedMinus / smoothedRange;
            var sum = plus[i].Value + minus[i].Value;
            dx[i] = sum == 0 ? 0 : 100 * Math.Abs(plus[i].Value - minus[i].Value) / sum;
        }
        var adx = SeriesMath.Wilder(dx, period, period);
        return [SeriesMath.Rounded(plus), SeriesMath.Rounded(minus), SeriesMath.Rounded(adx)];
    }

    // Aroon over period + 1 days: Up is 100 × (period − days since the highest high) / period, Down the same for the
    // lowest low, and the oscillator Up − Down. A tie counts the most recent day.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Aroon(
        TechnicalIndicatorInput bars,
        int period
    )
    {
        var count = bars.Closes.Count;
        var up = SeriesMath.Nulls(count);
        var down = SeriesMath.Nulls(count);
        var oscillator = SeriesMath.Nulls(count);
        for (var i = period; i < count; i++)
        {
            int highest = i - period,
                lowest = i - period;
            for (var j = i - period + 1; j <= i; j++)
            {
                if (bars.Highs[j] >= bars.Highs[highest])
                    highest = j;
                if (bars.Lows[j] <= bars.Lows[lowest])
                    lowest = j;
            }
            up[i] = 100m * (period - (i - highest)) / period;
            down[i] = 100m * (period - (i - lowest)) / period;
            oscillator[i] = up[i] - down[i];
        }
        return [SeriesMath.Rounded(up), SeriesMath.Rounded(down), SeriesMath.Rounded(oscillator)];
    }

    // The vortex indicator: VI+ sums the distance from each day's high to the previous low, VI- from each low to the
    // previous high, each over the period's summed true range between traded prices; VI+ above VI- reads as an uptrend.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Vortex(
        TechnicalIndicatorInput bars,
        int period
    )
    {
        var plus = SeriesMath.Nulls(bars.Closes.Count);
        var minus = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = period; i < bars.Closes.Count; i++)
        {
            decimal up = 0,
                down = 0,
                range = 0;
            for (var j = i - period + 1; j <= i; j++)
            {
                up += Math.Abs(bars.Highs[j] - bars.Lows[j - 1]);
                down += Math.Abs(bars.Lows[j] - bars.Highs[j - 1]);
                range += SeriesMath.TradedTrueRange(bars, j);
            }
            if (range == 0)
                continue;
            plus[i] = up / range;
            minus[i] = down / range;
        }
        return [SeriesMath.Rounded(plus), SeriesMath.Rounded(minus)];
    }
}
