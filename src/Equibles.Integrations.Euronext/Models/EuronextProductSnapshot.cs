namespace Equibles.Integrations.Euronext.Models;

// A complete product list: Listings are the market's own lines; a row linked to a venue another read market's list
// covers is that market's line, which its own list states, so it is counted and left out. UnclaimedRows are rows on a
// Euronext venue no read product list covers, which no pass can carry.
public class EuronextProductSnapshot
{
    public string MarketSlug { get; set; }
    public Uri SourceUrl { get; set; }
    public Uri GatewayUrl { get; set; }
    public DateTime CapturedAt { get; set; }
    public int TotalRecords { get; set; }
    public List<EuronextProductListing> Listings { get; set; } = [];
    public int SiblingMarketRows { get; set; }
    public int UnclaimedRows { get; set; }
}
