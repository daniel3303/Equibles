using Equibles.Prices.Data.Models;

namespace Equibles.Prices.Repositories.Technicals;

// Runs several indicators over one price read. The read holds the requested range plus the largest warm-up any
// indicator needs; each indicator then computes on its own slice (its own warm-up before renderFrom), so its
// values are the same whether it is asked for alone or beside others.
public static class TechnicalIndicatorCalculator
{
    public static int WarmupBars(IEnumerable<TechnicalIndicatorRequest> requests) =>
        Math.Min(
            TechnicalIndicatorCatalog.MaxWarmupBars,
            requests.Select(request => request.WarmupBars).DefaultIfEmpty(0).Max()
        );

    // A volume above this, once scaled to whole units, keeps fewer of its decimals, so a running total over the
    // longest read stays far inside a long.
    private const decimal MaxScaledVolume = 1_000_000_000_000_000m;

    // records: oldest first, warm-up bars before renderFrom. splitBoundary: the latest captured split inside the
    // read that raw bars cannot cross; a value whose look-back starts before it is left out, because bars on the
    // two sides may sit on different price bases.
    public static List<TechnicalIndicatorResult> Compute(
        IReadOnlyList<TechnicalIndicatorRequest> requests,
        IReadOnlyList<EquityDailyStockPrice> records,
        int renderFrom,
        DateOnly? splitBoundary
    ) =>
        Compute(
            requests,
            records
                .Select(record => new TechnicalIndicatorBar(
                    record.Date,
                    record.Open,
                    record.High,
                    record.Low,
                    record.Close,
                    record.Volume
                ))
                .ToList(),
            renderFrom,
            splitBoundary,
            TechnicalIndicatorSeriesTraits.Stock
        );

    // The same over any market's bars; traits say how the series is quoted (see TechnicalIndicatorSeriesTraits).
    public static List<TechnicalIndicatorResult> Compute(
        IReadOnlyList<TechnicalIndicatorRequest> requests,
        IReadOnlyList<TechnicalIndicatorBar> bars,
        int renderFrom,
        DateOnly? splitBoundary,
        TechnicalIndicatorSeriesTraits traits
    ) =>
        requests
            .Select(request => ComputeOne(request, bars, renderFrom, splitBoundary, traits))
            .ToList();

    private static TechnicalIndicatorResult ComputeOne(
        TechnicalIndicatorRequest request,
        IReadOnlyList<TechnicalIndicatorBar> records,
        int renderFrom,
        DateOnly? splitBoundary,
        TechnicalIndicatorSeriesTraits traits
    )
    {
        var sliceStart = Math.Max(0, renderFrom - request.WarmupBars);
        var (raw, priceExponent, volumeExponent) = Run(request, records, sliceStart, traits);
        var readsBack = request.ReadsBack;
        // A recursive value carries every bar from where its run starts, so a split inside the slice would leave it
        // out on every later row; past the split it runs again from the split day and counts once its own warm-up
        // fits after it.
        var restartAt = RestartAt(request, records, sliceStart, splitBoundary);
        var restarted = restartAt is { } start ? Run(request, records, start, traits).Values : null;

        var splitCut = false;
        var values = new List<IReadOnlyList<decimal?>>(raw.Count);
        for (var line = 0; line < raw.Count; line++)
        {
            var aligned = new decimal?[records.Count];
            for (var i = sliceStart; i < records.Count; i++)
            {
                if (restarted != null && restartAt is { } restartIndex && i >= restartIndex)
                {
                    var afterSplit = restarted[line][i - restartIndex];
                    if (afterSplit == null)
                        continue;
                    if (i - restartIndex < request.WarmupBars)
                    {
                        splitCut = true;
                        continue;
                    }
                    aligned[i] = afterSplit;
                    continue;
                }
                var value = raw[line][i - sliceStart];
                if (value == null)
                    continue;
                var windowStart = readsBack is { } bars
                    ? Math.Max(sliceStart, i - bars + 1)
                    : sliceStart;
                if (splitBoundary is { } split && records[windowStart].Date < split)
                {
                    splitCut = true;
                    continue;
                }
                aligned[i] = value;
            }
            values.Add(aligned);
        }

        return new TechnicalIndicatorResult(
            request,
            values,
            sliceStart,
            readsBack ?? (restartAt != null ? request.WarmupBars + 1 : records.Count - sliceStart),
            splitCut
        )
        {
            ExtraDecimals = request
                .Definition.Outputs.Select(output =>
                    output.PriceScaling * priceExponent + output.VolumeScaling * volumeExponent
                )
                .ToList(),
        };
    }

    // Prices are multiplied by 10^priceExponent and volumes by 10^volumeExponent before the formulas run, and each
    // output is divided back by the powers it moves with, so a sub-cent coin keeps its digits past the formulas'
    // rounding. The volume exponent is the series' own volume decimals, lowered while the slice's largest volume would
    // pass MaxScaledVolume. A column that divides by volume (ease of movement) shrinks as volumes are scaled up and would
    // lose its decimals to the formulas' rounding, so its prices are scaled up enough to keep them. Both depend on this
    // indicator's slice and outputs only, never on the other indicators asked.
    private static (
        IReadOnlyList<IReadOnlyList<decimal?>> Values,
        int PriceExponent,
        int VolumeExponent
    ) Run(
        TechnicalIndicatorRequest request,
        IReadOnlyList<TechnicalIndicatorBar> records,
        int start,
        TechnicalIndicatorSeriesTraits traits
    )
    {
        var slice = records.Skip(start).ToList();
        var volumeExponent = traits.VolumeDecimals;
        var largestVolume = slice.Count == 0 ? 0m : slice.Max(bar => Math.Abs(bar.Volume));
        while (largestVolume * PowerOfTen(volumeExponent) > MaxScaledVolume)
            volumeExponent--;
        var priceExponent = traits.PriceExponent;
        foreach (var output in request.Definition.Outputs)
        {
            var lost = -(
                output.PriceScaling * priceExponent + output.VolumeScaling * volumeExponent
            );
            if (lost > 0 && output.PriceScaling > 0)
                priceExponent += (lost + output.PriceScaling - 1) / output.PriceScaling;
        }
        var priceScale = PowerOfTen(priceExponent);
        var volumeScale = PowerOfTen(volumeExponent);
        var input = new TechnicalIndicatorInput(
            slice.Select(bar => Scaled(bar.Open, priceScale)).ToList(),
            slice.Select(bar => Scaled(bar.High, priceScale)).ToList(),
            slice.Select(bar => Scaled(bar.Low, priceScale)).ToList(),
            slice.Select(bar => Scaled(bar.Close, priceScale)).ToList(),
            slice.Select(bar => (long)Math.Round(Scaled(bar.Volume, volumeScale))).ToList()
        )
        {
            SessionsPerYear = traits.SessionsPerYear,
        };
        var values = request.Definition.Compute(input, request.Arguments);
        if (priceScale == 1m && volumeScale == 1m)
            return (values, priceExponent, volumeExponent);
        var outputs = request.Definition.Outputs;
        var unscaled = values
            .Select(
                (line, index) =>
                {
                    var factor =
                        Power(priceScale, outputs[index].PriceScaling)
                        * Power(volumeScale, outputs[index].VolumeScaling);
                    return factor == 1m
                        ? line
                        : (IReadOnlyList<decimal?>)line.Select(value => value / factor).ToList();
                }
            )
            .ToList();
        return (unscaled, priceExponent, volumeExponent);
    }

    // A factor of 1 leaves the value as stored, so a stock series computes exactly as it always has.
    private static decimal Scaled(decimal value, decimal scale) =>
        scale == 1m ? value : value * scale;

    private static decimal PowerOfTen(int exponent) => Power(10m, exponent);

    private static decimal Power(decimal value, int exponent)
    {
        var result = 1m;
        for (var i = 0; i < Math.Abs(exponent); i++)
            result *= value;
        return exponent < 0 ? 1m / result : result;
    }

    // The first bar on or after a split inside a recursive indicator's slice; null for windowed and anchored
    // indicators, whose values already say on their own whether they reach across.
    private static int? RestartAt(
        TechnicalIndicatorRequest request,
        IReadOnlyList<TechnicalIndicatorBar> records,
        int sliceStart,
        DateOnly? splitBoundary
    )
    {
        if (
            request.ReadsBack != null
            || request.Definition.Anchored
            || splitBoundary is not { } split
            || sliceStart >= records.Count
            || records[sliceStart].Date >= split
        )
            return null;
        for (var i = sliceStart; i < records.Count; i++)
        {
            if (records[i].Date >= split)
                return i;
        }
        return null;
    }
}
