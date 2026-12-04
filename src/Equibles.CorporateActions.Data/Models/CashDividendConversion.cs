namespace Equibles.CorporateActions.Data.Models;

/// <summary>
/// How a payment no source states in the listing's currency was converted into it: the amount the issuer declared, in
/// its own currency, and the official rate that turned it into the stored amount.
/// </summary>
public class CashDividendConversion
{
    public string FromCurrency { get; set; }

    public decimal FromAmountPerShare { get; set; }

    /// <summary>Units of the payment's currency per one unit of <see cref="FromCurrency"/>.</summary>
    public decimal Rate { get; set; }

    /// <summary>The date of the official rate observation used.</summary>
    public DateOnly RateDate { get; set; }
}
