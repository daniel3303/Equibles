namespace Equibles.CommonStocks.BusinessLogic.Directory;

// One listed line and the evidence that ends it, for EquityDirectorySnapshotManager.Withdraw.
public class EquityDirectoryWithdrawalInput
{
    public string Source { get; set; }
    public string SourceRecordKey { get; set; }
    public string PayloadJson { get; set; }
    public string MarketCountryCode { get; set; }
    public string MarketIdentifierCode { get; set; }
    public string Isin { get; set; }
    public string Ticker { get; set; }

    // An effective register end revokes this exact claim. A line with another current claim stays listed.
    public string ListingIdentifier { get; set; }
    public DateOnly? EffectiveEnd { get; set; }

    // As EquityDirectorySnapshotInput states them, for the line that takes over the company's presentation.
    public IReadOnlyCollection<string> ExtendedSessionMarketIdentifierCodes { get; set; } = [];
    public IReadOnlyDictionary<string, string> MarketCurrencies { get; set; } =
        new Dictionary<string, string>();
}
