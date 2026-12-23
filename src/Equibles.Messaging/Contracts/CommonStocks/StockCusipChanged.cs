namespace Equibles.Messaging.Contracts.CommonStocks;

// Raised when a CUSIP an issuer claims is set, recorded or moved (typically the FTD
// scraper seeding a previously-null CUSIP). Lets the Holdings module rescan the
// quarterly 13F data sets processed before the change for filings that name it.
public record StockCusipChanged(
    Guid CommonStockId,
    string Ticker,
    string PreviousCusip,
    string Cusip,
    // Every CUSIP this change made resolve to another security, or newly to one or to none, with
    // the other CUSIPs of the listings those left or joined: an alias or a sibling listing is
    // announced under the presentation CUSIP above, which did not change. Null or empty when the
    // publisher does not say, which reads as any CUSIP of the issuer.
    IReadOnlyList<string> ChangedCusips = null
);
