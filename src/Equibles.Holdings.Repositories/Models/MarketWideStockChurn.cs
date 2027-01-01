namespace Equibles.Holdings.Repositories.Models;

public class MarketWideStockChurn
{
    public Guid CommonStockId { get; set; }

    /// <summary>As on <see cref="MarketWideStockActivity.EquityListingId"/>.</summary>
    public Guid? EquityListingId { get; set; }

    public string ProductTicker { get; set; }

    // Filers who reported a position in the current quarter but not in the prior quarter.
    public int NewFilerCount { get; set; }

    // Filers who reported a position in the prior quarter but not in the current quarter.
    public int SoldOutFilerCount { get; set; }

    public RankedSecurity Security => new(CommonStockId, EquityListingId);
}
