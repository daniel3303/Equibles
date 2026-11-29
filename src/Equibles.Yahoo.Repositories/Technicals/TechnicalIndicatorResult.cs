namespace Equibles.Yahoo.Repositories.Technicals;

// One indicator's values, one list per output, aligned to every loaded bar (null before its own slice starts,
// while its window fills, and where its look-back crosses a split). SliceStart is the first bar it read;
// ReadsBack is how many bars each value reads ending at its own (the whole slice for a recursive indicator).
public sealed record TechnicalIndicatorResult(
    TechnicalIndicatorRequest Request,
    IReadOnlyList<IReadOnlyList<decimal?>> Values,
    int SliceStart,
    int ReadsBack,
    bool SplitCut
);
