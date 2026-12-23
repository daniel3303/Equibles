using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.Data.Models;

/// <summary>
/// An as-reported cash dividend for a <see cref="Issuer"/>.
/// <see cref="ExDate"/> is the ex-dividend date (the first trading day the
/// stock trades without the dividend) and <see cref="AmountPerShare"/> is the
/// declared cash amount in major currency units per share. Attributed observations are unique
/// per listing and ex-date; earlier issuer-only observations retain their separate identity.
/// </summary>
[Index(nameof(PriceAdjustmentAppliedTime))]
public class CashDividend
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    // Earlier captures did not retain the source listing or denomination.
    public Guid? EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    [MaxLength(3)]
    public string Currency { get; set; }

    public DateOnly ExDate { get; set; }

    public decimal AmountPerShare { get; set; }

    /// <summary>
    /// The kinds of payment <see cref="AmountPerShare"/> is made of, where the capturing source classifies its
    /// payments; <see cref="CashDividendKinds.None"/> where it does not.
    /// </summary>
    public CashDividendKinds Kinds { get; set; }

    /// <summary>
    /// The part of <see cref="AmountPerShare"/> that hands the holder's capital back and is no income: null while
    /// <see cref="Kinds"/> is none, zero where the payment is classified and none of it is capital. The price falls
    /// by the whole amount, so price adjustment reads that, and a yield reads <see cref="IncomePerShare"/>.
    /// </summary>
    public decimal? ReturnOfCapitalPerShare { get; set; }

    /// <summary>
    /// The part of <see cref="AmountPerShare"/> paid in shares and not in cash, at the value the source gives it, which
    /// is no income: null while the form of payment is not established, zero where it is established as all cash. It
    /// stands while the amount does; a new amount leaves the form open again.
    /// </summary>
    public decimal? InKindPerShare { get; set; }

    /// <summary>
    /// The amount less its return of capital and its part in shares; the whole amount where neither is known. Not a
    /// column: a query subtracts the columns itself.
    /// </summary>
    [NotMapped]
    public decimal IncomePerShare =>
        AmountPerShare - (ReturnOfCapitalPerShare ?? 0m) - (InKindPerShare ?? 0m);

    /// <summary>
    /// The record and payment dates the issuer declared, where the capturing source states them
    /// (an exchange's dividend record does; a price feed's adjustment history does not). Null is
    /// unstated, never "none".
    /// </summary>
    public DateOnly? RecordDate { get; set; }

    public DateOnly? PaymentDate { get; set; }

    /// <summary>The other ex-date that reconciliation verified was a copy of this payment.
    /// Null until the dated declarations have been checked.</summary>
    public DateOnly? SupersededPriceExDate { get; set; }

    public CashDividendSource Source { get; set; }

    /// <summary>
    /// The amount another source last stated for this ex-date, whether or not it agrees with
    /// <see cref="AmountPerShare"/>. Null where no other source stated one since the column exists; a date another
    /// source filled in says nothing of its amount.
    /// </summary>
    public decimal? SecondSourceAmountPerShare { get; set; }

    /// <summary>
    /// Set only where no source states the payment in <see cref="Currency"/>: the declared currency and amount, and the
    /// official rate that converted it into <see cref="AmountPerShare"/>. A source that states the amount replaces a
    /// converted one, and a converted amount never replaces a stated one.
    /// </summary>
    [MaxLength(3)]
    public string ConvertedFromCurrency { get; set; }

    public decimal? ConvertedFromAmountPerShare { get; set; }

    /// <summary>Units of <see cref="Currency"/> per one unit of <see cref="ConvertedFromCurrency"/>.</summary>
    public decimal? ConversionRate { get; set; }

    public DateOnly? ConversionRateDate { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The amount incorporated into the last full price-history reconciliation. Keeping the
    /// applied value makes a restatement by an older worker detectable even when that worker does
    /// not know to clear <see cref="PriceAdjustmentAppliedTime"/>.
    /// </summary>
    public decimal? PriceAdjustmentAppliedAmountPerShare { get; set; }

    /// <summary>
    /// Null while this dividend still requires a full provider-history reconciliation of the
    /// captured listing's price series.
    /// </summary>
    public DateTime? PriceAdjustmentAppliedTime { get; set; }

    /// <summary>
    /// When a full provider-history replacement served bars well past this dividend's ex-date
    /// without it. The dividend stays unapplied but stops queueing reconciliation until it changes.
    /// </summary>
    public DateTime? PriceAdjustmentUnservedTime { get; set; }
}
