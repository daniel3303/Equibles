namespace Equibles.Prices.Repositories.Technicals.Formulas;

internal static class ChannelFormulas
{
    // Keltner Channels as TradingView draws them: the EMA of the close, with bands `multiplier` ATRs either side, from
    // the ema and atr indicators' formulas.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Keltner(
        TechnicalIndicatorInput bars,
        int period,
        decimal multiplier,
        int atrPeriod
    )
    {
        var middle = TechnicalIndicatorService.ComputeEma(bars.Closes, period);
        var atr = TechnicalIndicatorService.ComputeAtr(
            bars.Highs,
            bars.Lows,
            bars.Closes,
            atrPeriod
        );
        var count = bars.Closes.Count;
        var lower = SeriesMath.Nulls(count);
        var upper = SeriesMath.Nulls(count);
        for (var i = 0; i < count; i++)
        {
            if (middle[i] is not { } center || atr[i] is not { } range)
                continue;
            lower[i] = center - multiplier * range;
            upper[i] = center + multiplier * range;
        }
        var centers = middle.Select((center, i) => lower[i] == null ? null : center).ToArray();
        return [SeriesMath.Rounded(lower), SeriesMath.Rounded(centers), SeriesMath.Rounded(upper)];
    }

    // Donchian Channels: the highest high and lowest low over the period including the day itself, as TradingView
    // takes them, and their midpoint.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Donchian(
        TechnicalIndicatorInput bars,
        int period
    )
    {
        var count = bars.Closes.Count;
        var lower = SeriesMath.Nulls(count);
        var middle = SeriesMath.Nulls(count);
        var upper = SeriesMath.Nulls(count);
        for (var i = period - 1; i < count; i++)
        {
            upper[i] = SeriesMath.Highest(bars.Highs, i, period);
            lower[i] = SeriesMath.Lowest(bars.Lows, i, period);
            middle[i] = (upper[i] + lower[i]) / 2;
        }
        return [SeriesMath.Rounded(lower), SeriesMath.Rounded(middle), SeriesMath.Rounded(upper)];
    }

    // Moving-average envelopes: the simple average of the close with bands a fixed percent above and below it.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Envelopes(
        IReadOnlyList<decimal> closes,
        int period,
        decimal percent
    )
    {
        var middle = SeriesMath.Average(closes.Select(close => (decimal?)close).ToList(), period);
        var lower = middle.Select(value => value * (1 - percent / 100)).ToArray();
        var upper = middle.Select(value => value * (1 + percent / 100)).ToArray();
        return [SeriesMath.Rounded(lower), SeriesMath.Rounded(middle), SeriesMath.Rounded(upper)];
    }
}
