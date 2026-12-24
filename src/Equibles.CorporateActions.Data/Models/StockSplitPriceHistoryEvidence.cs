namespace Equibles.CorporateActions.Data.Models;

/// <summary>What one listing's stored daily closes say about a captured split.</summary>
public enum StockSplitPriceHistoryEvidence
{
    /// <summary>The closes on both sides of the split sit on one basis, so a figure may be read across it.</summary>
    Continuous,

    /// <summary>The closes as traded show that the stored history was not restated by this ratio.</summary>
    Contradicted,

    /// <summary>The closes were judged and prove neither.</summary>
    Unproven,
}
