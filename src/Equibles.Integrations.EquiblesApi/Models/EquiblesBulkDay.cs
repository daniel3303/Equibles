namespace Equibles.Integrations.EquiblesApi.Models;

// Every US listing that traded on one session, by symbol.
public class EquiblesBulkDay
{
    public DateOnly Date { get; set; }
    public int Count { get; set; }
    public List<EquiblesBulkBar> Data { get; set; } = [];
}
