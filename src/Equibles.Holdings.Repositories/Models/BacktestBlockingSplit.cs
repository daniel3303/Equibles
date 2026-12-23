namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// A captured split no certified price history covers, which a simulated holding or the benchmark
/// would cross. <paramref name="ListedTicker"/> is the exact listing it belongs to.
/// </summary>
public sealed record BacktestBlockingSplit(string ListedTicker, DateOnly EffectiveDate)
{
    /// <summary>The benchmark's own split, which leaves every portfolio without a result.</summary>
    public bool IsBenchmark { get; init; }
}
