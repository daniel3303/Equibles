namespace Equibles.Prices.Repositories.Technicals;

// One indicator's values, one list per output, aligned to every loaded bar (null before its own slice starts,
// while its window fills, and where its look-back crosses a split or, for an indicator that reads them, holds a day
// without its open, high and low). SliceStart is the first bar it read;
// ReadsBack is how many bars each value reads ending at its own: the whole slice for a recursive indicator, or its
// warm-up plus one once it restarted at a split, where a value counts only when that span fits after the split.
public sealed record TechnicalIndicatorResult(
    TechnicalIndicatorRequest Request,
    IReadOnlyList<IReadOnlyList<decimal?>> Values,
    int SliceStart,
    int ReadsBack,
    bool SplitCut
)
{
    // Whether a value from the first printed day on was left out for a day without its open, high and low.
    public bool RangeCut { get; init; }

    // Per output, how many more decimals the values carry than the catalogue prints: a series computed scaled up (a
    // coin priced below a cent) is divided back, so its price columns hold that many more digits. Zero for a stock.
    public IReadOnlyList<int> ExtraDecimals { get; init; } = [];
}
