namespace Equibles.EquityMarkets.BusinessLogic.Directory;

// A complete directory capture, or the individually corroborated rows of a register-led pass.
// The latter are never reconciled by absence.
public sealed class EquityMarketDirectorySnapshot
{
    public string EvidenceSource { get; set; }
    public Uri SourceUrl { get; set; }
    public DateTime CapturedAt { get; set; }
    public string PayloadJson { get; set; }
    public List<EquityMarketDirectoryRow> Rows { get; set; } = [];

    // Lines the source read but could not carry as a row: this market's lines it cannot store, and for Euronext's
    // product lists also rows on a venue no read market's list claims. A line left out must not go unnoticed, so the number is counted
    // and reported.
    public int Excluded { get; set; }

    // Set only by a source that read its whole, non-empty list and found every line another market's, stated by that
    // market's own list: the market lists none here, so an empty capture may withdraw its last lines.
    public bool ProvesNoListing { get; set; }
}
