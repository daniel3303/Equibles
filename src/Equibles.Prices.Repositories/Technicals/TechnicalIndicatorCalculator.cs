using Equibles.Prices.Data.Models;

namespace Equibles.Prices.Repositories.Technicals;

// Runs several indicators over one price read. The read holds the requested range plus the largest warm-up any
// indicator needs; each indicator then computes on its own slice (its own warm-up before renderFrom), so its
// values are the same whether it is asked for alone or beside others. A day whose open, high or low is not known enters
// no value of an indicator that reads it.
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
        var readsBack = request.ReadsBack;
        var recursive = readsBack == null && !request.Definition.Anchored;
        var splitAt = recursive ? RestartAt(records, sliceStart, splitBoundary) : null;
        var withoutRange = LastWithoutRange(request, records, sliceStart);
        var scale = ScaleOf(request, records.Skip(sliceStart).ToList(), traits);

        var splitCut = false;
        var rangeCut = withoutRange.Length > 0 && withoutRange[^1] >= renderFrom;
        var values = request.Definition.Outputs.Select(_ => new decimal?[records.Count]).ToList();
        var runs = recursive
            ? Runs(records.Count, sliceStart, splitAt, withoutRange)
            : [new Run(sliceStart, records.Count, Restarted: false)];
        foreach (var run in runs)
        {
            var countsFrom = run.Restarted ? run.Start + request.WarmupBars : run.Start;
            var afterSplit = run.Start == splitAt;
            // Too short for its warm-up, so it is not worth computing: a long history can hold many such runs.
            if (run.Restarted && !afterSplit && countsFrom >= run.End)
            {
                rangeCut |= run.End > renderFrom;
                continue;
            }
            var raw = Compute(
                request,
                records.Skip(run.Start).Take(run.End - run.Start).ToList(),
                scale,
                traits
            );
            for (var line = 0; line < raw.Count; line++)
            {
                for (var i = run.Start; i < run.End; i++)
                {
                    if (raw[line][i - run.Start] is not { } value)
                        continue;
                    var windowStart = readsBack is { } bars
                        ? Math.Max(sliceStart, i - bars + 1)
                        : run.Start;
                    if (splitBoundary is { } split && records[windowStart].Date < split)
                        splitCut = true;
                    else if (withoutRange[i] >= windowStart)
                        rangeCut |= i >= renderFrom;
                    else if (i >= countsFrom)
                        values[line][i] = value;
                    else if (afterSplit)
                        splitCut = true;
                    else
                        rangeCut |= i >= renderFrom;
                }
            }
        }

        return new TechnicalIndicatorResult(
            request,
            values,
            sliceStart,
            readsBack ?? (splitAt != null ? request.WarmupBars + 1 : records.Count - sliceStart),
            splitCut
        )
        {
            RangeCut = rangeCut,
            ExtraDecimals = request
                .Definition.Outputs.Select(output =>
                    output.PriceScaling * scale.PriceExponent
                    + output.VolumeScaling * scale.VolumeExponent
                )
                .ToList(),
        };
    }

    // Bars from Start up to End that a recursive indicator computes on in one go.
    private readonly record struct Run(int Start, int End, bool Restarted);

    // A recursive value carries every bar from where its run starts, so a split, or a day without the prices it reads,
    // would leave it out on every later row. Past either it runs again, and counts once its own warm-up fits after it.
    private static List<Run> Runs(int count, int sliceStart, int? splitAt, int[] withoutRange)
    {
        var runs = new List<Run>();
        var start = sliceStart;
        for (var i = sliceStart; i < count; i++)
        {
            var missing = withoutRange[i] == i;
            if (!missing && i != splitAt)
                continue;
            if (i > start)
                runs.Add(new Run(start, i, Restarted: start > sliceStart));
            start = missing ? i + 1 : i;
        }
        if (start < count)
            runs.Add(new Run(start, count, Restarted: start > sliceStart));
        return runs;
    }

    // For each bar, the latest one of the slice up to it whose open, high or low the indicator reads and nobody
    // published; -1 where there is none.
    private static int[] LastWithoutRange(
        TechnicalIndicatorRequest request,
        IReadOnlyList<TechnicalIndicatorBar> records,
        int sliceStart
    )
    {
        var last = new int[records.Count];
        var latest = -1;
        for (var i = 0; i < records.Count; i++)
        {
            if (i >= sliceStart && !HasPricesFor(request.Definition, records[i]))
                latest = i;
            last[i] = latest;
        }
        return last;
    }

    private static bool HasPricesFor(
        TechnicalIndicatorDefinition definition,
        TechnicalIndicatorBar bar
    ) => (!definition.UsesRange || bar.HasRange) && (!definition.UsesOpen || bar.HasOpen);

    // Prices are multiplied by 10^priceExponent and volumes by 10^volumeExponent before the formulas run, and each
    // output is divided back by the powers it moves with, so a sub-cent coin keeps its digits past the formulas'
    // rounding. The volume exponent is the series' own volume decimals, lowered while the slice's largest volume would
    // pass MaxScaledVolume. A column that divides by volume (ease of movement) shrinks as volumes are scaled up and would
    // lose its decimals to the formulas' rounding, so its prices are scaled up enough to keep them. Both depend on this
    // indicator's slice and outputs only, never on the other indicators asked.
    private static (int PriceExponent, int VolumeExponent) ScaleOf(
        TechnicalIndicatorRequest request,
        IReadOnlyList<TechnicalIndicatorBar> slice,
        TechnicalIndicatorSeriesTraits traits
    )
    {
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
        return (priceExponent, volumeExponent);
    }

    private static IReadOnlyList<IReadOnlyList<decimal?>> Compute(
        TechnicalIndicatorRequest request,
        IReadOnlyList<TechnicalIndicatorBar> run,
        (int PriceExponent, int VolumeExponent) scale,
        TechnicalIndicatorSeriesTraits traits
    )
    {
        var priceScale = PowerOfTen(scale.PriceExponent);
        var volumeScale = PowerOfTen(scale.VolumeExponent);
        var input = new TechnicalIndicatorInput(
            run.Select(bar => bar.Open is { } open ? Scaled(open, priceScale) : (decimal?)null)
                .ToList(),
            run.Select(bar => Scaled(bar.High, priceScale)).ToList(),
            run.Select(bar => Scaled(bar.Low, priceScale)).ToList(),
            run.Select(bar => Scaled(bar.Close, priceScale)).ToList(),
            run.Select(bar => (long)Math.Round(Scaled(bar.Volume, volumeScale))).ToList()
        )
        {
            SessionsPerYear = traits.SessionsPerYear,
        };
        var values = request.Definition.Compute(input, request.Arguments);
        if (priceScale == 1m && volumeScale == 1m)
            return values;
        var outputs = request.Definition.Outputs;
        return values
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

    // The first bar on or after a split inside a recursive indicator's slice.
    private static int? RestartAt(
        IReadOnlyList<TechnicalIndicatorBar> records,
        int sliceStart,
        DateOnly? splitBoundary
    )
    {
        if (
            splitBoundary is not { } split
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
