using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CorporateActions.Data.Models;

/// <summary>
/// A payment one source states and the listing's own prices contradict, kept as evidence apart from
/// <see cref="CashDividend"/> so no reader of dividends sees it. Unique per listing, ex-date and source; it leaves once
/// a stored payment holds it, or the same source states another amount the prices allow.
/// </summary>
public class CashDividendRefusal
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    [Required, MaxLength(3)]
    public string Currency { get; set; }

    public DateOnly ExDate { get; set; }

    public decimal AmountPerShare { get; set; }

    public DateOnly? RecordDate { get; set; }

    public DateOnly? PaymentDate { get; set; }

    public CashDividendSource Source { get; set; }

    public CashDividendKinds Kinds { get; set; }

    public decimal? ReturnOfCapitalPerShare { get; set; }

    public decimal? InKindPerShare { get; set; }

    public CashDividendRefusalReason Reason { get; set; }

    /// <summary>The close the amount was judged against, in major currency units, and its session.</summary>
    public decimal PreviousClose { get; set; }

    public DateOnly PreviousCloseDate { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
