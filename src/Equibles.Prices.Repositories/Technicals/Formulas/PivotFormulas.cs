namespace Equibles.Prices.Repositories.Technicals.Formulas;

// Floor-trader levels in force on each day, from the high, low and close of the `period` sessions before it, as a
// chart draws them on the day they apply to: the default of one session gives the classic daily levels.
internal static class PivotFormulas
{
    // TradingView's Traditional levels: P is the typical price, R1 = 2P − L, S1 = 2P − H, R2 and S2 one range from
    // P, R3 = H + 2(P − L) and S3 = L − 2(H − P). Outputs P, R1, R2, R3, S1, S2, S3.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Classic(
        TechnicalIndicatorInput bars,
        int period
    ) =>
        Levels(
            bars,
            period,
            7,
            (high, low, close, pivot, levels) =>
            {
                var range = high - low;
                levels[0] = pivot;
                levels[1] = 2 * pivot - low;
                levels[2] = pivot + range;
                levels[3] = high + 2 * (pivot - low);
                levels[4] = 2 * pivot - high;
                levels[5] = pivot - range;
                levels[6] = low - 2 * (high - pivot);
            }
        );

    // Fibonacci levels: 0.382, 0.618 and 1 range either side of the typical price. Outputs P, R1, R2, R3, S1, S2, S3.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Fibonacci(
        TechnicalIndicatorInput bars,
        int period
    ) =>
        Levels(
            bars,
            period,
            7,
            (high, low, close, pivot, levels) =>
            {
                var range = high - low;
                levels[0] = pivot;
                levels[1] = pivot + 0.382m * range;
                levels[2] = pivot + 0.618m * range;
                levels[3] = pivot + range;
                levels[4] = pivot - 0.382m * range;
                levels[5] = pivot - 0.618m * range;
                levels[6] = pivot - range;
            }
        );

    // Camarilla levels: 1.1 × the range over 12, 6, 4 and 2 either side of the close; P is the typical price, as
    // TradingView prints it. Outputs P, R1, R2, R3, R4, S1, S2, S3, S4.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Camarilla(
        TechnicalIndicatorInput bars,
        int period
    ) =>
        Levels(
            bars,
            period,
            9,
            (high, low, close, pivot, levels) =>
            {
                var range = 1.1m * (high - low);
                levels[0] = pivot;
                levels[1] = close + range / 12;
                levels[2] = close + range / 6;
                levels[3] = close + range / 4;
                levels[4] = close + range / 2;
                levels[5] = close - range / 12;
                levels[6] = close - range / 6;
                levels[7] = close - range / 4;
                levels[8] = close - range / 2;
            }
        );

    private delegate void Fill(
        decimal high,
        decimal low,
        decimal close,
        decimal pivot,
        decimal?[] levels
    );

    private static IReadOnlyList<IReadOnlyList<decimal?>> Levels(
        TechnicalIndicatorInput bars,
        int period,
        int count,
        Fill fill
    )
    {
        var lines = Enumerable
            .Range(0, count)
            .Select(_ => SeriesMath.Nulls(bars.Closes.Count))
            .ToArray();
        var levels = new decimal?[count];
        for (var i = period; i < bars.Closes.Count; i++)
        {
            var high = SeriesMath.Highest(bars.Highs, i - 1, period);
            var low = SeriesMath.Lowest(bars.Lows, i - 1, period);
            var close = bars.Closes[i - 1];
            fill(high, low, close, (high + low + close) / 3, levels);
            for (var line = 0; line < count; line++)
                lines[line][i] = levels[line];
        }
        return lines.Select(SeriesMath.Rounded).ToList();
    }
}
