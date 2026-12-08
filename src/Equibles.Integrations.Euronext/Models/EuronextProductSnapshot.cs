namespace Equibles.Integrations.Euronext.Models;

// A complete product list: Listings are the market's own lines; a row linked to a sibling market's venue is that
// market's line, which its own list states, so it is counted and left out.
public class EuronextProductSnapshot
{
    public string MarketSlug { get; set; }
    public Uri SourceUrl { get; set; }
    public Uri GatewayUrl { get; set; }
    public DateTime CapturedAt { get; set; }
    public int TotalRecords { get; set; }
    public List<EuronextProductListing> Listings { get; set; } = [];
    public int SiblingMarketRows { get; set; }
}
