namespace Equibles.Integrations.EquiblesApi.Models;

// A US stock whose daily prices the account adjusted on one day, with the splits and dividends it applied then.
public class EquiblesPriceAdjustment
{
    public string Ticker { get; set; }
    public List<EquiblesSplit> Splits { get; set; } = [];
    public List<EquiblesDividend> Dividends { get; set; } = [];
}
