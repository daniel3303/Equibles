namespace Equibles.Integrations.EquiblesApi.Models;

// One page of a listing's daily bars, with the notice the account sends when the ticker no longer trades.
public class EquiblesPriceHistory
{
    public List<EquiblesDailyBar> Data { get; set; } = [];
    public EquiblesListingNotice ListingNotice { get; set; }
}
