namespace Equibles.Integrations.Euronext.Models;

// One row of a Euronext exchange-traded product list: the list states no venue column, so the venue is the one its
// product link names, and the currency is the one its last-price cell states (none before the line's first trade).
public class EuronextProductListing
{
    public string Name { get; set; }
    public string Isin { get; set; }
    public string Symbol { get; set; }
    public string MarketIdentifierCode { get; set; }
    public string ReportedCurrency { get; set; }
    public Uri SourceUrl { get; set; }
}
