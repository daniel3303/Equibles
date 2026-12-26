namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Original 13F filings by number, quarter-end and filer. A filer with two of them for one quarter-end
/// holds the sums.
/// </summary>
public sealed class LateCusipBook
{
    private static readonly IReadOnlyDictionary<string, LateCusipHolding> Nobody =
        new Dictionary<string, LateCusipHolding>();

    private readonly Dictionary<
        string,
        SortedDictionary<DateOnly, IReadOnlyDictionary<string, LateCusipHolding>>
    > _numbers;

    /// <param name="filings">Filings that hold shares, in any order.</param>
    public LateCusipBook(IEnumerable<LateCusipFiling> filings) =>
        _numbers = filings
            .GroupBy(row => row.Cusip, StringComparer.Ordinal)
            .ToDictionary(
                number => number.Key,
                number => new SortedDictionary<
                    DateOnly,
                    IReadOnlyDictionary<string, LateCusipHolding>
                >(
                    number
                        .GroupBy(row => row.ReportDate)
                        .ToDictionary(
                            quarter => quarter.Key,
                            quarter =>
                                (IReadOnlyDictionary<string, LateCusipHolding>)
                                    quarter
                                        .GroupBy(row => row.FilerCik, StringComparer.Ordinal)
                                        .ToDictionary(
                                            filer => filer.Key,
                                            filer => Sum(filer.ToList()),
                                            StringComparer.Ordinal
                                        )
                        )
                ),
                StringComparer.Ordinal
            );

    /// <summary>The quarter-ends at which a filer holds the number, oldest first.</summary>
    public IEnumerable<DateOnly> Quarters(string cusip) =>
        _numbers.TryGetValue(cusip, out var quarters) ? quarters.Keys : [];

    /// <summary>The number's holdings at a quarter-end, by filer.</summary>
    public IReadOnlyDictionary<string, LateCusipHolding> At(string cusip, DateOnly quarter) =>
        cusip != null
        && _numbers.TryGetValue(cusip, out var quarters)
        && quarters.TryGetValue(quarter, out var holdings)
            ? holdings
            : Nobody;

    private static LateCusipHolding Sum(IReadOnlyList<LateCusipFiling> filings) =>
        new(
            filings.Sum(row => row.Shares),
            filings.Sum(row => Math.Max(row.FiledValue ?? 0, 0)),
            filings.All(row => row.IsInDollars == filings[0].IsInDollars)
                ? filings[0].IsInDollars
                : null
        );
}
