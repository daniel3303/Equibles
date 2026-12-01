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

    // records: oldest first, warm-up bars before renderFrom. splitBoundary: the latest captured split inside the
    // read that raw bars cannot cross; a value whose look-back starts before it is left out, because bars on the
    // two sides may sit on different price bases.
    public static List<TechnicalIndicatorResult> Compute(
        IReadOnlyList<TechnicalIndicatorRequest> requests,
        IReadOnlyList<EquityDailyStockPrice> records,
        int renderFrom,
        DateOnly? splitBoundary
    ) =>
        requests
            .Select(request => ComputeOne(request, records, renderFrom, splitBoundary))
            .ToList();

    private static TechnicalIndicatorResult ComputeOne(
        TechnicalIndicatorRequest request,
        IReadOnlyList<EquityDailyStockPrice> records,
        int renderFrom,
        DateOnly? splitBoundary
    )
    {
        var sliceStart = Math.Max(0, renderFrom - request.WarmupBars);
        var raw = Run(request, records, sliceStart);
        var readsBack = request.ReadsBack;
        // A recursive value carries every bar from where its run starts, so a split inside the slice would leave it
        // out on every later row; past the split it runs again from the split day and counts once its own warm-up
        // fits after it.
        var restartAt = RestartAt(request, records, sliceStart, splitBoundary);
        var restarted = restartAt is { } start ? Run(request, records, start) : null;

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
        );
    }

    private static IReadOnlyList<IReadOnlyList<decimal?>> Run(
        TechnicalIndicatorRequest request,
        IReadOnlyList<EquityDailyStockPrice> records,
        int start
    )
    {
        var slice = records.Skip(start).ToList();
        var input = new TechnicalIndicatorInput(
            slice.Select(bar => bar.Open).ToList(),
            slice.Select(bar => bar.High).ToList(),
            slice.Select(bar => bar.Low).ToList(),
            slice.Select(bar => bar.Close).ToList(),
            slice.Select(bar => bar.Volume).ToList()
        );
        return request.Definition.Compute(input, request.Arguments);
    }

    // The first bar on or after a split inside a recursive indicator's slice; null for windowed and anchored
    // indicators, whose values already say on their own whether they reach across.
    private static int? RestartAt(
        TechnicalIndicatorRequest request,
        IReadOnlyList<EquityDailyStockPrice> records,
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
