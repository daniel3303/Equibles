namespace Equibles.CorporateActions.Data.Models;

// A source-neutral cash-dividend observation handed to
// CashDividendCaptureManager for upsert. Each capturing source maps its own
// payload to this DTO at its worker boundary (mirrors CapturedSplit), so the
// manager stays decoupled from any one integration.
public class CapturedDividend
{
    public DateOnly ExDate { get; set; }
    public decimal AmountPerShare { get; set; }
    public string Currency { get; set; }

    // Stated only by a source that carries the declaration (an exchange's record); null means unstated.
    public DateOnly? RecordDate { get; set; }
    public DateOnly? PaymentDate { get; set; }
    public CashDividendSource Source { get; set; }

    // Stated only by a source that classifies its payments: what this payment is, and how much of the amount hands
    // capital back (zero for an income kind). A source that classifies nothing leaves both unset.
    public CashDividendKinds Kinds { get; set; }
    public decimal? ReturnOfCapitalPerShare { get; set; }

    // Stated by a source that knows the form of payment: the part paid in shares, with its kind, or zero for all cash,
    // which can be known before the kinds are.
    public decimal? InKindPerShare { get; set; }

    // Set only where no source states the payment in Currency and the amount was converted from the declared one.
    public CashDividendConversion Conversion { get; set; }
}
