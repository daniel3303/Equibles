namespace Equibles.Holdings.Repositories;

/// <summary>One security's closes as the simulation reads them, day after day.</summary>
public interface IBacktestPriceSeries
{
    /// <summary>The last close on or before <paramref name="date"/>; null when there is none.</summary>
    decimal? PriceOn(DateOnly date);

    /// <summary>
    /// Whether the close in force on <paramref name="earlier"/> can be compared with one of
    /// <paramref name="later"/>: it exists, and no uncertified split took effect in between.
    /// </summary>
    bool AreComparable(DateOnly earlier, DateOnly later);
}
