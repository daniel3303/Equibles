namespace Equibles.EquityMarkets.BusinessLogic.Directory;

public sealed class EquityMarketDirectoryImportResult
{
    public int Listings { get; set; }
    public int Imported { get; set; }
    public int Current { get; set; }

    // Rows admitted as a line their company requested on a market that does not home the share; counted within Imported,
    // Current and Failed as well, and logged with the cycle only (the registration row keeps no column for it).
    public int Requested { get; set; }

    // Rows admitted as a second line of a share held on another market, counted and logged as Requested is.
    public int SecondLines { get; set; }

    // Second lines left for a later pass by the pass's limit on new ones; counted within Skipped as well.
    public int Deferred { get; set; }
    public int Skipped { get; set; }
    public int Excluded { get; set; }
    public int Failed { get; set; }
    public string Error { get; set; }
}
