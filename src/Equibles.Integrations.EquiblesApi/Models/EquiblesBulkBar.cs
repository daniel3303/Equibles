namespace Equibles.Integrations.EquiblesApi.Models;

// One listing's row in the market's daily file; the file names the session once, and the client copies it to Date.
public class EquiblesBulkBar : EquiblesDailyBar
{
    public string Ticker { get; set; }
    public string Currency { get; set; }
}
