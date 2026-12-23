namespace Equibles.Prices.Repositories.Technicals.Formulas;

// Oscillators built from averages and rates of change of the close.
internal static class PriceOscillatorFormulas
{
    // The percentage price oscillator: MACD as a percent of the slow EMA, so stocks at different prices compare,
    // with an EMA signal line and the histogram between them.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Ppo(
        IReadOnlyList<decimal> closes,
        int fastPeriod,
        int slowPeriod,
        int signalPeriod
    )
    {
        var fast = SeriesMath.Ema(closes, fastPeriod);
        var slow = SeriesMath.Ema(closes, slowPeriod);
        var line = SeriesMath.Nulls(closes.Count);
        for (var i = 0; i < line.Length; i++)
        {
            if (fast[i] is { } f && slow[i] is { } s && s != 0)
                line[i] = 100m * (f - s) / s;
        }
        var signal = SeriesMath.Ema(line, signalPeriod);
        var histogram = line.Select((value, i) => value - signal[i]).ToArray();
        return
        [
            SeriesMath.Rounded(line),
            SeriesMath.Rounded(signal),
            SeriesMath.Rounded(histogram),
        ];
    }

    // The absolute price oscillator: the fast EMA minus the slow one, the MACD line for any two periods.
    public static IReadOnlyList<decimal?> Apo(
        IReadOnlyList<decimal> closes,
        int fastPeriod,
        int slowPeriod
    )
    {
        var fast = SeriesMath.Ema(closes, fastPeriod);
        var slow = SeriesMath.Ema(closes, slowPeriod);
        return SeriesMath.Rounded(fast.Select((value, i) => value - slow[i]).ToArray());
    }

    // TRIX: the one-day percent change of a triple EMA of the close, with an EMA signal line. TradingView alone
    // scales it by 10,000 over the log of the close; this is the percent form the other libraries print.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Trix(
        IReadOnlyList<decimal> closes,
        int period,
        int signalPeriod
    )
    {
        var triple = SeriesMath.Ema(SeriesMath.Ema(SeriesMath.Ema(closes, period), period), period);
        var line = SeriesMath.Nulls(closes.Count);
        for (var i = 1; i < line.Length; i++)
        {
            if (triple[i] is { } today && triple[i - 1] is { } before && before != 0)
                line[i] = 100m * (today - before) / before;
        }
        var signal = SeriesMath.Ema(line, signalPeriod);
        return [SeriesMath.Rounded(line), SeriesMath.Rounded(signal)];
    }

    // The detrended price oscillator as TradingView draws it by default: the close minus the simple average as it
    // stood period / 2 + 1 sessions earlier, so it reads only past bars (the centred form shifts the line back).
    public static IReadOnlyList<decimal?> Dpo(IReadOnlyList<decimal> closes, int period)
    {
        var shift = DpoShift(period);
        var average = SeriesMath.Average(closes.Select(close => (decimal?)close).ToList(), period);
        var result = SeriesMath.Nulls(closes.Count);
        for (var i = shift; i < closes.Count; i++)
            result[i] = closes[i] - average[i - shift];
        return SeriesMath.Rounded(result);
    }

    public static int DpoShift(int period) => period / 2 + 1;

    // The Coppock curve: the weighted average of the sum of a long and a short rate of change.
    public static IReadOnlyList<decimal?> Coppock(
        IReadOnlyList<decimal> closes,
        int wmaPeriod,
        int longPeriod,
        int shortPeriod
    )
    {
        var longChange = SeriesMath.PercentChange(closes, longPeriod);
        var shortChange = SeriesMath.PercentChange(closes, shortPeriod);
        var sum = longChange.Select((value, i) => value + shortChange[i]).ToList();
        return SeriesMath.Rounded(SeriesMath.Weighted(sum, wmaPeriod));
    }

    // Pring's Know Sure Thing: four rates of change, each smoothed by its own simple average and weighted 1 to 4, with
    // a simple average of the sum as its signal line.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Kst(
        IReadOnlyList<decimal> closes,
        IReadOnlyList<int> rocPeriods,
        IReadOnlyList<int> smaPeriods,
        int signalPeriod
    )
    {
        var line = SeriesMath.Nulls(closes.Count);
        for (var i = 0; i < line.Length; i++)
            line[i] = 0m;
        for (var k = 0; k < 4; k++)
        {
            var smoothed = SeriesMath.Average(
                SeriesMath.PercentChange(closes, rocPeriods[k]),
                smaPeriods[k]
            );
            for (var i = 0; i < line.Length; i++)
                line[i] += (k + 1) * smoothed[i];
        }
        var signal = SeriesMath.Average(line, signalPeriod);
        return [SeriesMath.Rounded(line), SeriesMath.Rounded(signal)];
    }

    // The true strength index: the double EMA of the daily change in the close over the double EMA of its size,
    // times 100, with an EMA signal line, as TradingView draws it; null until the close first moves. Both chains
    // decay alike over unchanged closes, so the line settles; they run in double, because in decimal they would
    // stall a few steps above zero after a long flat run and read 100.
    public static IReadOnlyList<IReadOnlyList<decimal?>> Tsi(
        IReadOnlyList<decimal> closes,
        int longPeriod,
        int shortPeriod,
        int signalPeriod
    )
    {
        var change = new double?[closes.Count];
        var size = new double?[closes.Count];
        for (var i = 1; i < closes.Count; i++)
        {
            change[i] = (double)(closes[i] - closes[i - 1]);
            size[i] = Math.Abs(change[i].Value);
        }
        var top = SeriesMath.Ema(SeriesMath.Ema(change, longPeriod), shortPeriod);
        var bottom = SeriesMath.Ema(SeriesMath.Ema(size, longPeriod), shortPeriod);
        var line = SeriesMath.Nulls(closes.Count);
        for (var i = 0; i < line.Length; i++)
        {
            if (top[i] is { } t && bottom[i] is { } b && b > 0)
                line[i] = (decimal)(100 * t / b);
        }
        var signal = SeriesMath.Ema(line, signalPeriod);
        return [SeriesMath.Rounded(line), SeriesMath.Rounded(signal)];
    }
}
