namespace Equibles.Prices.Repositories.Technicals;

// One catalogue entry. Every surface (MCP, REST, the assistant, cards, docs) reads it, so an indicator is added once.
public sealed class TechnicalIndicatorDefinition
{
    public string Id { get; init; }

    public string Name { get; init; }

    // The column prefix, such as SMA in SMA(50).
    public string ShortName { get; init; }

    public TechnicalIndicatorFamily Family { get; init; }

    // One line on how the values are read.
    public string Reading { get; init; }

    public IReadOnlyList<string> Aliases { get; init; } = [];

    public IReadOnlyList<TechnicalIndicatorParameter> Parameters { get; init; } = [];

    public IReadOnlyList<TechnicalIndicatorOutput> Outputs { get; init; } = [];

    // Reads traded volume, so a market without a meaningful volume does not serve it.
    public bool UsesVolume { get; init; }

    // Reads the high or low, so a day that has only its close (see TechnicalIndicatorBar.HasRange) has no value and
    // enters none. An indicator of closes and volumes is unaffected.
    public bool UsesRange { get; init; }

    // Reads the open, which can be missing on a day that has its range (see TechnicalIndicatorBar.HasOpen).
    public bool UsesOpen { get; init; }

    // Starts on the first bar of the requested range instead of warming up on earlier bars (a running total).
    public bool Anchored { get; init; }

    // Bars read before the range so its first value is complete; recursive smoothing gets a fixed count, so a
    // value depends only on that count and never on the other indicators in one call.
    public Func<IReadOnlyList<decimal>, int> WarmupBars { get; init; }

    // How many bars each value reads, ending at its own; null when it carries every bar computed before it.
    public Func<IReadOnlyList<decimal>, int?> ReadsBack { get; init; }

    // A check across parameters, such as a fast period below the slow one; null when the arguments fit.
    public Func<IReadOnlyList<decimal>, string> Validate { get; init; }

    // One value list per output, aligned to the input bars.
    public Func<
        TechnicalIndicatorInput,
        IReadOnlyList<decimal>,
        IReadOnlyList<IReadOnlyList<decimal?>>
    > Compute { get; init; }
}
