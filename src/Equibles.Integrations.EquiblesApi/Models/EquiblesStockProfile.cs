namespace Equibles.Integrations.EquiblesApi.Models;

// The parts of a stock's profile an install keeps: where the company is classified, and its website.
public class EquiblesStockProfile
{
    public string Ticker { get; set; }
    public string Sector { get; set; }
    public string Industry { get; set; }
    public string Website { get; set; }
}
