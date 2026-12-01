namespace Equibles.Prices.Mcp.Captures;

// One indicator of a capture: its catalogue id, the heading it printed (SMA(50)), its parameters, and per line
// (Lines[i]) the value printed on each bar (Values[i][bar]; null where the table prints a dash). Each value reads
// ReadsBack bars ending at its own; WarmupDates are the bars before the first printed row that the first values
// read, oldest first.
public sealed record StockIndicatorCaptureSeries(
    string Id,
    string Label,
    string Parameters,
    IReadOnlyList<string> Lines,
    IReadOnlyList<IReadOnlyList<decimal?>> Values,
    int ReadsBack,
    IReadOnlyList<DateOnly> WarmupDates
)
{
    // Per line, the decimals the values carry past the catalogue's (TechnicalIndicatorResult.ExtraDecimals).
    public IReadOnlyList<int> ExtraDecimals { get; init; } = [];
}
