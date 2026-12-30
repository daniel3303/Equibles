namespace Equibles.Prices.Data.Prices;

/// <summary>Why the stored sessions before and after a day cannot share one <see cref="PriceBar"/>.</summary>
public enum PriceBarBreakKind
{
    /// <summary>A recorded split the stored history is not confirmed restated for.</summary>
    Split,

    /// <summary>
    /// The stored prices before and after the day are confirmed to disagree on one price level, with no split to
    /// explain it. It never stands for a split, whatever the size of the step.
    /// </summary>
    PriceDiscrepancy,
}
