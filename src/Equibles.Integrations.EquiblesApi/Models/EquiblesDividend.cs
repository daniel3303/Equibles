namespace Equibles.Integrations.EquiblesApi.Models;

public class EquiblesDividend
{
    public DateOnly ExDate { get; set; }
    public decimal AmountPerShare { get; set; }
    public string Currency { get; set; }
    public DateOnly? RecordDate { get; set; }
    public DateOnly? PaymentDate { get; set; }
}
