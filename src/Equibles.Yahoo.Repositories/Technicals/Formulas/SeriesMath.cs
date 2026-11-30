namespace Equibles.Yahoo.Repositories.Technicals.Formulas;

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

    // The true range: the day's high-low range widened to the previous close; the first bar has only its own range.
    public static decimal TrueRange(TechnicalIndicatorInput bars, int i) =>
        i == 0
            ? bars.Highs[0] - bars.Lows[0]
            : Math.Max(bars.Highs[i], bars.Closes[i - 1])
                - Math.Min(bars.Lows[i], bars.Closes[i - 1]);

    public static decimal Typical(TechnicalIndicatorInput bars, int i) =>
        (bars.Highs[i] + bars.Lows[i] + bars.Closes[i]) / 3;

    public static decimal Median(TechnicalIndicatorInput bars, int i) =>
        (bars.Highs[i] + bars.Lows[i]) / 2;
}
