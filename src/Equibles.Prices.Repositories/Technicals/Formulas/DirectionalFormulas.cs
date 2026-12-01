namespace Equibles.Prices.Repositories.Technicals.Formulas;

internal static class DirectionalFormulas
{
    // Wilder's directional movement: +DM and −DM from each day's move beyond the previous high or low, the true
    // range, all three smoothed from the second bar; +DI and −DI are the smoothed moves as a share of the smoothed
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
            range[i] = SeriesMath.TrueRange(bars, i);
        }

        var smoothedPlus = SeriesMath.Wilder(plusMove, 1, period);
        var smoothedMinus = SeriesMath.Wilder(minusMove, 1, period);
        var smoothedRange = SeriesMath.Wilder(range, 1, period);
        var plus = SeriesMath.Nulls(count);
        var minus = SeriesMath.Nulls(count);
        var dx = new decimal[count];
        for (var i = period; i < count; i++)
        {
            var total = smoothedRange[i].Value;
            plus[i] = total == 0 ? 0 : 100 * smoothedPlus[i].Value / total;
            minus[i] = total == 0 ? 0 : 100 * smoothedMinus[i].Value / total;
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
}
