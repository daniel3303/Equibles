namespace Equibles.Prices.Repositories.Technicals.Formulas;

// Pieces every formula shares. Lists are aligned to the input bars and null while a window fills; intermediate
// values stay unrounded and only a formula's outputs round, so a composite never compounds rounding.
internal static class SeriesMath
{
    private const int Digits = 4;

    public static decimal?[] Nulls(int count) => new decimal?[count];

    public static IReadOnlyList<decimal?> Rounded(decimal?[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] is { } value)
                values[i] = Math.Round(value, Digits);
        }
        return values;
    }

    // The highest of the `length` values ending at `end`.
    public static decimal Highest(IReadOnlyList<decimal> values, int end, int length)
    {
        var highest = values[end];
        for (var i = end - length + 1; i < end; i++)
            highest = Math.Max(highest, values[i]);
        return highest;
    }

    public static decimal Lowest(IReadOnlyList<decimal> values, int end, int length)
    {
        var lowest = values[end];
        for (var i = end - length + 1; i < end; i++)
            lowest = Math.Min(lowest, values[i]);
        return lowest;
    }

    // The simple average of the `length` values ending at each bar; null until that many values exist in a row.
    public static decimal?[] Average(IReadOnlyList<decimal?> values, int length)
    {
        var result = Nulls(values.Count);
        var run = 0;
        for (var i = 0; i < values.Count; i++)
        {
            run = values[i] == null ? 0 : run + 1;
            if (run < length)
                continue;
            var sum = 0m;
            for (var j = i - length + 1; j <= i; j++)
                sum += values[j].Value;
            result[i] = sum / length;
        }
        return result;
    }

    // Wilder's smoothing (an RMA): the simple average of the first `length` values, then
    // (previous × (length − 1) + value) / length. Values before `from` are skipped.
    public static decimal?[] Wilder(IReadOnlyList<decimal> values, int from, int length)
    {
        var result = Nulls(values.Count);
        if (values.Count - from < length)
            return result;
        var average = 0m;
        for (var i = from; i < from + length; i++)
            average += values[i];
        average /= length;
        result[from + length - 1] = average;
        for (var i = from + length; i < values.Count; i++)
        {
            average = (average * (length - 1) + values[i]) / length;
            result[i] = average;
        }
        return result;
    }

    // The exponential average of each unbroken run of values, seeded with the simple average of the run's first
    // `length` values; a missing value ends the run, and the average starts again after it.
    public static decimal?[] Ema(IReadOnlyList<decimal?> values, int length)
    {
        var result = Nulls(values.Count);
        var weight = 2m / (length + 1);
        decimal average = 0;
        var run = 0;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not { } value)
            {
                run = 0;
                average = 0;
                continue;
            }
            run++;
            if (run < length)
            {
                average += value;
                continue;
            }
            average =
                run == length ? (average + value) / length : average + (value - average) * weight;
            result[i] = average;
        }
        return result;
    }

    // The same average in double, for ratios of two averages that decay toward zero together: decimal stalls a few
    // steps above zero within a thousand quiet days, double only after several thousand.
    public static double?[] Ema(IReadOnlyList<double?> values, int length)
    {
        var result = new double?[values.Count];
        var weight = 2.0 / (length + 1);
        double average = 0;
        var run = 0;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not { } value)
            {
                run = 0;
                average = 0;
                continue;
            }
            run++;
            if (run < length)
            {
                average += value;
                continue;
            }
            average =
                run == length ? (average + value) / length : average + (value - average) * weight;
            result[i] = average;
        }
        return result;
    }

    public static decimal?[] Ema(IReadOnlyList<decimal> values, int length) =>
        Ema(values.Select(value => (decimal?)value).ToList(), length);

    // Linear weights 1 to `length`, the newest value weighted most; null until that many values exist in a row.
    public static decimal?[] Weighted(IReadOnlyList<decimal?> values, int length)
    {
        var result = Nulls(values.Count);
        var divisor = length * (length + 1m) / 2;
        var run = 0;
        for (var i = 0; i < values.Count; i++)
        {
            run = values[i] == null ? 0 : run + 1;
            if (run < length)
                continue;
            var sum = 0m;
            for (var weight = 1; weight <= length; weight++)
                sum += weight * values[i - length + weight].Value;
            result[i] = sum / divisor;
        }
        return result;
    }

    // The change from the value `length` bars earlier, in percent; null when that value was 0.
    public static decimal?[] PercentChange(IReadOnlyList<decimal> values, int length)
    {
        var result = Nulls(values.Count);
        for (var i = length; i < values.Count; i++)
        {
            if (values[i - length] != 0)
                result[i] = 100m * (values[i] - values[i - length]) / values[i - length];
        }
        return result;
    }

    // Wilder's ATR unrounded, as the atr indicator computes it: seeded with the first `length` true ranges, bar 0's
    // own range included.
    public static decimal?[] Atr(TechnicalIndicatorInput bars, int length) =>
        Wilder(
            Enumerable.Range(0, bars.Closes.Count).Select(i => TrueRange(bars, i)).ToList(),
            0,
            length
        );

    // The true range: the day's high-low range widened to the previous close; the first bar has only its own range.
    public static decimal TrueRange(TechnicalIndicatorInput bars, int i) =>
        i == 0
            ? bars.Highs[0] - bars.Lows[0]
            : Math.Max(bars.Highs[i], bars.Closes[i - 1])
                - Math.Min(bars.Lows[i], bars.Closes[i - 1]);

    // The true range for studies that set it against traded highs and lows. A previous close outside its own day's range
    // counts as at that range's nearer end: from there, unlike from the close itself, no day's move beyond the previous
    // high or low is longer than its range, and a day without a range holds no move. In-range closes read as TrueRange.
    public static decimal TradedTrueRange(TechnicalIndicatorInput bars, int i)
    {
        if (i == 0)
            return bars.Highs[0] - bars.Lows[0];
        var previous = CloseWithin(bars, i - 1, bars.Lows[i - 1], bars.Highs[i - 1]);
        return Math.Max(bars.Highs[i], previous) - Math.Min(bars.Lows[i], previous);
    }

    // The close inside a range. A published close can lie just outside the day's traded range, and an oscillator that
    // places the close in a range would leave its bounds, so it counts as at the nearer end.
    public static decimal CloseWithin(
        TechnicalIndicatorInput bars,
        int i,
        decimal low,
        decimal high
    ) => Math.Clamp(bars.Closes[i], low, high);

    public static decimal Typical(TechnicalIndicatorInput bars, int i) =>
        (bars.Highs[i] + bars.Lows[i] + bars.Closes[i]) / 3;

    public static decimal Median(TechnicalIndicatorInput bars, int i) =>
        (bars.Highs[i] + bars.Lows[i]) / 2;
}
