namespace Equibles.Prices.Repositories.Technicals;

// One indicator's values, one list per output, aligned to every loaded bar (null before its own slice starts,
// while its window fills, and where its look-back crosses a split). SliceStart is the first bar it read;
// ReadsBack is how many bars each value reads ending at its own: the whole slice for a recursive indicator, or its
// warm-up plus one once it restarted at a split, where a value counts only when that span fits after the split.
public sealed record TechnicalIndicatorResult(
    TechnicalIndicatorRequest Request,
    IReadOnlyList<IReadOnlyList<decimal?>> Values,
    int SliceStart,
    int ReadsBack,
    bool SplitCut
);
