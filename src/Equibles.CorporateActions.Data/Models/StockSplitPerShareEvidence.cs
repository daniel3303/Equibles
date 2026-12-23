namespace Equibles.CorporateActions.Data.Models;

/// <summary>What the issuer's own restated comparatives say about a captured split ratio.</summary>
public enum StockSplitPerShareEvidence
{
    /// <summary>Per-share figures filed again after the event moved by this ratio.</summary>
    Moved,

    /// <summary>
    /// Per-share figures filed again after the event were not restated by this ratio: the event left
    /// the unit they are stated in alone, such as a depositary ratio change at an issuer that
    /// reports per ordinary share, a spin-off, or a split that never happened.
    /// </summary>
    Unmoved,
}
