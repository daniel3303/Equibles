namespace Equibles.Integrations.EquiblesApi.Models;

public class EquiblesPriceAdjustments
{
    public DateOnly Date { get; set; }
    public int Count { get; set; }
    public List<EquiblesPriceAdjustment> Data { get; set; } = [];
}
