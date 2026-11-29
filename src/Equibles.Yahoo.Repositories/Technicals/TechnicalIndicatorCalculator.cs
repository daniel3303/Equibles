using Equibles.Yahoo.Data.Models;

namespace Equibles.Yahoo.Repositories.Technicals;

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
        var slice = records.Skip(sliceStart).ToList();
        var input = new TechnicalIndicatorInput(
            slice.Select(bar => bar.High).ToList(),
            slice.Select(bar => bar.Low).ToList(),
            slice.Select(bar => bar.Close).ToList(),
            slice.Select(bar => bar.Volume).ToList()
        );
        var raw = request.Definition.Compute(input, request.Arguments);
        var readsBack = request.ReadsBack;

        var splitCut = false;
        var values = new List<IReadOnlyList<decimal?>>(raw.Count);
        foreach (var line in raw)
        {
            var aligned = new decimal?[records.Count];
            for (var i = sliceStart; i < records.Count; i++)
            {
                var value = line[i - sliceStart];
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
            readsBack ?? records.Count - sliceStart,
            splitCut
        );
    }
}
