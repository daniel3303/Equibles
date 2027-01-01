namespace Equibles.Integrations.EquiblesApi.Models;

public class EquiblesDividend
{
    public DateOnly ExDate { get; set; }
    public decimal AmountPerShare { get; set; }
    public string Currency { get; set; }
    public DateOnly? RecordDate { get; set; }
    public DateOnly? PaymentDate { get; set; }

    // The kinds of payment the amount is made of, by name, and the part of it that returns capital; none and null where
    // the account's source classifies nothing.
    public List<string> Kinds { get; set; } = [];
    public decimal? ReturnOfCapitalPerShare { get; set; }

    // The part of the amount paid in shares; null where the account has not established the form of payment.
    public decimal? InKindPerShare { get; set; }

    // Present only where no source states the payment in Currency and the account converted the declared amount.
    public EquiblesDividendConversion ConvertedFrom { get; set; }
}
