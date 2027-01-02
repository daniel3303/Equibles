namespace Equibles.Integrations.EquiblesApi.Models;

public class EquiblesDailyBar
{
    public DateOnly Date { get; set; }

    // Null when the account serves the session without its opening price (EquityDailyStockPrice.Open).
    public decimal? Open { get; set; }
    public decimal High { get; set; }
    public decimal Low { get; set; }
    public decimal Close { get; set; }
    public decimal AdjustedClose { get; set; }
    public long Volume { get; set; }
}
