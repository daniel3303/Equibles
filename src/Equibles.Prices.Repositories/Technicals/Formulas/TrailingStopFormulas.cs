namespace Equibles.Prices.Repositories.Technicals.Formulas;

internal static class TrailingStopFormulas
{
    // Wilder's parabolic SAR. Each day the stop moves toward the trend's extreme by the acceleration factor, which
    // starts at `start` and grows by `increment` with every new extreme up to `maximum`; a rising stop never sits above
    // the two previous lows (a falling one never below the two previous highs). When the low breaks a rising stop the
    // trend turns, the stop jumps to the old extreme and the factor resets. The first trend is a guess from the first
    // two closes, so values start at the first reversal.
    public static IReadOnlyList<decimal?> ParabolicSar(
        TechnicalIndicatorInput bars,
        decimal start,
        decimal increment,
        decimal maximum
    )
    {
        var count = bars.Closes.Count;
        var result = SeriesMath.Nulls(count);
        if (count < 2)
            return result;

        var rising = bars.Closes[1] >= bars.Closes[0];
        var extreme = rising ? bars.Highs[0] : bars.Lows[0];
        var stop = rising ? bars.Lows[0] : bars.Highs[0];
        var factor = start;
        var reversed = false;
        for (var i = 1; i < count; i++)
        {
            var next = stop + factor * (extreme - stop);
            if (rising)
            {
                next = Math.Min(next, bars.Lows[i - 1]);
                if (i >= 2)
                    next = Math.Min(next, bars.Lows[i - 2]);
                if (bars.Lows[i] < next)
                {
                    (rising, reversed, next, extreme, factor) = (
                        false,
                        true,
                        extreme,
                        bars.Lows[i],
                        start
                    );
                }
                else if (bars.Highs[i] > extreme)
                {
                    extreme = bars.Highs[i];
                    factor = Math.Min(factor + increment, maximum);
                }
            }
            else
            {
                next = Math.Max(next, bars.Highs[i - 1]);
                if (i >= 2)
                    next = Math.Max(next, bars.Highs[i - 2]);
                if (bars.Highs[i] > next)
                {
                    (rising, reversed, next, extreme, factor) = (
                        true,
                        true,
                        extreme,
                        bars.Highs[i],
                        start
                    );
                }
                else if (bars.Lows[i] < extreme)
                {
                    extreme = bars.Lows[i];
                    factor = Math.Min(factor + increment, maximum);
                }
            }
            stop = next;
            if (reversed)
                result[i] = stop;
        }
        return SeriesMath.Rounded(result);
    }

    // Supertrend as TradingView computes it: bands `multiplier` ATRs either side of the day's midpoint, each band
    // only tightening while the previous close stays inside it; the line is the lower band in an uptrend and the upper
    // band in a downtrend, and the trend turns when the close crosses the band it follows. It starts on the first ATR
    // day as a downtrend.
    public static IReadOnlyList<decimal?> Supertrend(
        TechnicalIndicatorInput bars,
        int period,
        decimal multiplier
    )
    {
        var count = bars.Closes.Count;
        var result = SeriesMath.Nulls(count);
        var atr = TechnicalIndicatorService.ComputeAtr(bars.Highs, bars.Lows, bars.Closes, period);
        decimal upper = 0,
            lower = 0;
        var rising = false;
        var started = false;
        for (var i = 0; i < count; i++)
        {
            if (atr[i] is not { } range)
                continue;
            var middle = SeriesMath.Median(bars, i);
            var basicUpper = middle + multiplier * range;
            var basicLower = middle - multiplier * range;
            if (!started)
            {
                (upper, lower, rising, started) = (basicUpper, basicLower, false, true);
            }
            else
            {
                var previousClose = bars.Closes[i - 1];
                upper = basicUpper < upper || previousClose > upper ? basicUpper : upper;
                lower = basicLower > lower || previousClose < lower ? basicLower : lower;
                rising = rising ? bars.Closes[i] >= lower : bars.Closes[i] > upper;
            }
            result[i] = rising ? lower : upper;
        }
        return SeriesMath.Rounded(result);
    }

    // Chandelier exits: the period's highest high less `multiplier` ATRs for a long position, its lowest low plus as
    // many for a short one, with the atr indicator's ATR before its rounding, which the multiplier would magnify.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Chandelier(
        TechnicalIndicatorInput bars,
        int period,
        decimal multiplier
    )
    {
        var atr = SeriesMath.Atr(bars, period);
        var longStop = SeriesMath.Nulls(bars.Closes.Count);
        var shortStop = SeriesMath.Nulls(bars.Closes.Count);
        for (var i = period - 1; i < bars.Closes.Count; i++)
        {
            if (atr[i] is not { } range)
                continue;
            longStop[i] = SeriesMath.Highest(bars.Highs, i, period) - multiplier * range;
            shortStop[i] = SeriesMath.Lowest(bars.Lows, i, period) + multiplier * range;
        }
        return [SeriesMath.Rounded(longStop), SeriesMath.Rounded(shortStop)];
    }
}
