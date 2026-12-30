namespace Equibles.Prices.Data.Prices;

/// <summary>Why the stored sessions before and after a day cannot share one <see cref="PriceBar"/>.</summary>
public enum PriceBarBreakKind
{
    /// <summary>A recorded split the stored history is not confirmed restated for.</summary>
    Split,
}
