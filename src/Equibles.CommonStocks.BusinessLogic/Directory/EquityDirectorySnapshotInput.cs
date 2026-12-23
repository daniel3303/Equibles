namespace Equibles.CommonStocks.BusinessLogic.Directory;

// A complete authoritative market directory, validated by its source adapter before reconciliation.
public class EquityDirectorySnapshotInput
{
    public string Source { get; set; }
    public string EvidenceSource { get; set; }
    public string SourceRecordKey { get; set; }
    public string PayloadJson { get; set; }
    public DateTime ObservedAt { get; set; }
    public string MarketCountryCode { get; set; }
    public IReadOnlyList<string> MarketIdentifierCodes { get; set; } = [];
    public IReadOnlyList<EquityDirectoryListingKey> Listings { get; set; } = [];

    // Which half of the market the capture states: a venue's share list and its exchange-traded product list are
    // separate captures, and each withdraws only its own absentees, never the other's listings.
    public bool ExchangeTradedProducts { get; set; }

    // Every extended-session venue code in the catalog, so a company whose presented line the capture withdraws never
    // moves onto one; a host directory with no such sessions leaves it empty.
    public IReadOnlyList<string> ExtendedSessionMarketIdentifierCodes { get; set; } = [];

    // Every catalog venue code's market currency, so a withdrawn presentation moves onto its share's line in that
    // currency; a host directory that leaves it empty moves no company by currency.
    public IReadOnlyDictionary<string, string> MarketCurrencies { get; set; } =
        new Dictionary<string, string>();

    // The market's venue codes that admit second lines. A second line on any other code, or whose share no other market
    // holds any more (EquityIssuerRepository.GetSecondLineAnchors), is withdrawn although the capture states it.
    public IReadOnlyList<string> SecondLineMarketIdentifierCodes { get; set; } = [];

    // An empty capture is refused as a failed read unless its source proved the market lists nothing here; only then
    // may a capture without rows withdraw the market's last listings. It withdraws every active listed line of its half
    // on the market's venues, whichever source claimed it, so it is safe only for a source without its own listing
    // identifiers (the manager refuses one that has bound any) whose market has no other source for that half.
    public bool ProvesNoListing { get; set; }
}
