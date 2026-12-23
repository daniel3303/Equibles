using Equibles.Prices.Repositories.Technicals;

namespace Equibles.Prices.Mcp.Contracts;

/// <summary>
/// A market besides stocks whose daily bars GetTechnicalIndicators reads when called with its <see cref="Name"/> as
/// market. A deployment that holds such a market registers one; nothing is registered by default, and the tool then
/// reads stocks only.
/// </summary>
public interface ITechnicalIndicatorMarket
{
    /// <summary>The market argument that selects it, such as crypto.</summary>
    string Name { get; }

    /// <summary>
    /// Other words a caller may pass as market for it, such as cryptocurrency for crypto. Answers always print
    /// <see cref="Name"/>.
    /// </summary>
    IReadOnlyList<string> Aliases => [];

    /// <summary>One phrase on what it reads, such as "a coin such as BTC, in US dollars".</summary>
    string Description { get; }

    /// <summary>False when its volume is no market volume, so indicators that read volume are refused by name.</summary>
    bool ServesVolume { get; }

    /// <summary>
    /// The bars of <paramref name="symbol"/> from <paramref name="start"/> to <paramref name="end"/>, plus up to
    /// <paramref name="warmupBars"/> earlier bars before them, for the current caller; or an answer to give instead.
    /// </summary>
    Task<TechnicalIndicatorMarketRead> Read(
        string symbol,
        DateOnly start,
        DateOnly end,
        int warmupBars,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// What a market read: bars oldest first with the warm-up bars before <see cref="RenderFrom"/>, how they are quoted,
/// and notes printed under the table. <see cref="Error"/> set means the tool answers with it alone.
/// </summary>
public sealed record TechnicalIndicatorMarketRead
{
    public string Error { get; init; }

    /// <summary>The symbol as answers print it, such as BTC or EUR/USD.</summary>
    public string Symbol { get; init; }

    /// <summary>What the table is about, such as "BTC in US dollars, UTC days".</summary>
    public string Title { get; init; }

    public IReadOnlyList<TechnicalIndicatorBar> Bars { get; init; } = [];

    public int RenderFrom { get; init; }

    public TechnicalIndicatorSeriesTraits Traits { get; init; } =
        TechnicalIndicatorSeriesTraits.Stock;

    /// <summary>The unit price columns are in, such as "US dollars".</summary>
    public string PriceUnit { get; init; }

    /// <summary>The unit volume is counted in, such as BTC.</summary>
    public string VolumeUnit { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = [];

    public static TechnicalIndicatorMarketRead Failed(string error) => new() { Error = error };
}
