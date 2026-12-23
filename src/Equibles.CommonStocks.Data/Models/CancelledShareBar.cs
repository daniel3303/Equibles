namespace Equibles.CommonStocks.Data.Models;

/// <summary>Whether the holders of two numbers continue so plainly that the old share was not cancelled.</summary>
public enum CancelledShareBar
{
    NotPassed,

    /// <summary>They continue at another count; it stands only when a split or a receipt's title explains the ratio.</summary>
    PassedByRatio,

    Passed,
}
