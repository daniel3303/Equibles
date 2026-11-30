namespace Equibles.Integrations.EquiblesApi.Models;

// Sent with a ticker that no longer trades: "delisted", "renamed" (with the ticker the company trades under now) or
// "other-security". The bars it comes with are then the retired listing's own.
public class EquiblesListingNotice
{
    public string Status { get; set; }
    public string Ticker { get; set; }
    public DateOnly? DelistedOn { get; set; }
    public string SuccessorTicker { get; set; }
}
