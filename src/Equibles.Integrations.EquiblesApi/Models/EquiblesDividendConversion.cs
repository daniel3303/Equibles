namespace Equibles.Integrations.EquiblesApi.Models;

// The declared currency and amount a converted payment came from, and the official rate (units of the payment's
// currency per one unit of the declared one) on the date that converted it.
public class EquiblesDividendConversion
{
    public string Currency { get; set; }
    public decimal AmountPerShare { get; set; }
    public decimal Rate { get; set; }
    public DateOnly? RateDate { get; set; }
}
