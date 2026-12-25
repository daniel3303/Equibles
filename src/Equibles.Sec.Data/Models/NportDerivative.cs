using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// What a Form NPORT-P holding states about the derivative contract it is (Item C.11). A holding
/// has one <see cref="NportDerivativePart.Contract"/> row, and further rows only where the report
/// states a nested underlying derivative, basket components, or a second counterparty, notional or
/// other reference identifier.
///
/// Every column is what the report states, null where it states nothing: an FX contract states the
/// two amounts exchanged and no notional, and an option states shares or a principal amount.
/// Notional is exposure while <see cref="NportHolding.ValueUsd"/> is value, so the two are never
/// added, and a notional is never a share of net assets.
///
/// The reference identifiers name the security the contract refers to, not one the fund owns. They
/// stay out of <see cref="NportHolding.Cusip"/> and <see cref="NportHolding.Isin"/>, which every
/// "who holds this stock" read matches on.
/// </summary>
[PrimaryKey(nameof(NportHoldingId), nameof(Ordinal))]
public class NportDerivative
{
    public Guid NportHoldingId { get; set; }
    public virtual NportHolding NportHolding { get; set; }

    /// <summary>The row's place among the holding's rows, in filing order; the contract is 0.</summary>
    public int Ordinal { get; set; }

    public NportDerivativePart Part { get; set; }

    /// <summary>The holding's 1-based place in the report's schedule of investments.</summary>
    public int SchedulePosition { get; set; }

    /// <summary>
    /// The filed kind: "FWD", "FUT", "SWP", "OPT", "SWO" (swaption), "WAR" (warrant) or "OTH". Set
    /// on contracts and underlying derivatives.
    /// </summary>
    [MaxLength(8)]
    public string Category { get; set; }

    /// <summary>The filer's own words for an "OTH" contract.</summary>
    [MaxLength(512)]
    public string Description { get; set; }

    /// <summary>
    /// An underlying derivative's own title. The contract's title is <see cref="NportHolding.Title"/>.
    /// </summary>
    [MaxLength(512)]
    public string Title { get; set; }

    [MaxLength(512)]
    public string CounterpartyName { get; set; }

    [MaxLength(32)]
    public string CounterpartyLei { get; set; }

    /// <summary>The name of the index, basket, component or issuer the row refers to.</summary>
    [MaxLength(512)]
    public string ReferenceName { get; set; }

    /// <summary>The title of the reference issue, when the reference is a security.</summary>
    [MaxLength(512)]
    public string ReferenceTitle { get; set; }

    /// <summary>The filer's narrative description of the index or basket.</summary>
    [MaxLength(512)]
    public string ReferenceDescription { get; set; }

    /// <summary>
    /// The index's identifier as the filer writes it. Free text even where it looks like a CUSIP
    /// or an ISIN, so it never links to a security.
    /// </summary>
    [MaxLength(256)]
    public string IndexIdentifier { get; set; }

    [MaxLength(16)]
    public string ReferenceCusip { get; set; }

    [MaxLength(32)]
    public string ReferenceIsin { get; set; }

    [MaxLength(64)]
    public string ReferenceTicker { get; set; }

    /// <summary>
    /// Another identifier the report gives the reference instrument or component. Free text even
    /// where it looks like a CUSIP, so it stays with <see cref="ReferenceOtherDescription"/> and
    /// never fills <see cref="ReferenceCusip"/>.
    /// </summary>
    [MaxLength(256)]
    public string ReferenceOtherIdentifier { get; set; }

    /// <summary>The kind of identifier in <see cref="ReferenceOtherIdentifier"/>, e.g. "Internal".</summary>
    [MaxLength(256)]
    public string ReferenceOtherDescription { get; set; }

    /// <summary>The filed notional, signed as filed; filers differ on signing a short contract.</summary>
    public decimal? NotionalAmount { get; set; }

    [MaxLength(8)]
    public string NotionalCurrency { get; set; }

    /// <summary>The principal amount an option or swaption is written on.</summary>
    public decimal? PrincipalAmount { get; set; }

    [MaxLength(8)]
    public string PrincipalCurrency { get; set; }

    /// <summary>
    /// The share count an option or warrant states. Some filers give shares per contract, others
    /// the total, so it is no basis for a computed notional.
    /// </summary>
    public decimal? ShareCount { get; set; }

    /// <summary>The amount an FX forward or swap purchases, signed as filed.</summary>
    public decimal? PurchasedAmount { get; set; }

    [MaxLength(8)]
    public string PurchasedCurrency { get; set; }

    /// <summary>The amount an FX forward or swap sells, signed as filed.</summary>
    public decimal? SoldAmount { get; set; }

    [MaxLength(8)]
    public string SoldCurrency { get; set; }

    /// <summary>The expiration, termination or settlement date, whichever the kind states.</summary>
    public DateOnly? ExpirationDate { get; set; }

    public decimal? StrikePrice { get; set; }

    [MaxLength(8)]
    public string StrikeCurrency { get; set; }

    /// <summary>"Put" or "Call".</summary>
    [MaxLength(8)]
    public string PutOrCall { get; set; }

    /// <summary>"Written" or "Purchased".</summary>
    [MaxLength(16)]
    public string WrittenOrPurchased { get; set; }

    /// <summary>
    /// "Long" or "Short", which only futures and forwards on something other than currencies
    /// state. A swap states none, and none may be inferred from the sign of its amounts.
    /// </summary>
    [MaxLength(16)]
    public string PayoffProfile { get; set; }

    /// <summary>What a swap receives: "Fixed", "Floating" or "Other".</summary>
    [MaxLength(16)]
    public string ReceiveType { get; set; }

    /// <summary>The fixed rate received, as filed; filers differ on percent against fraction.</summary>
    public decimal? ReceiveFixedRate { get; set; }

    [MaxLength(256)]
    public string ReceiveFloatingIndex { get; set; }

    /// <summary>The spread over the index received, as filed; filers differ on its unit.</summary>
    public decimal? ReceiveFloatingSpread { get; set; }

    /// <summary>The swap receive leg's stated amount, signed as filed.</summary>
    public decimal? ReceiveAmount { get; set; }

    [MaxLength(8)]
    public string ReceiveCurrency { get; set; }

    [MaxLength(512)]
    public string ReceiveDescription { get; set; }

    /// <summary>What a swap pays: "Fixed", "Floating" or "Other".</summary>
    [MaxLength(16)]
    public string PayType { get; set; }

    /// <summary>The fixed rate paid, as filed; filers differ on percent against fraction.</summary>
    public decimal? PayFixedRate { get; set; }

    [MaxLength(256)]
    public string PayFloatingIndex { get; set; }

    /// <summary>The spread over the index paid, as filed; filers differ on its unit.</summary>
    public decimal? PayFloatingSpread { get; set; }

    /// <summary>The swap pay leg's stated amount, signed as filed.</summary>
    public decimal? PayAmount { get; set; }

    [MaxLength(8)]
    public string PayCurrency { get; set; }

    [MaxLength(512)]
    public string PayDescription { get; set; }

    /// <summary>The upfront payment stated on a swap, signed as filed.</summary>
    public decimal? UpfrontPaymentAmount { get; set; }

    [MaxLength(8)]
    public string UpfrontPaymentCurrency { get; set; }

    /// <summary>The upfront receipt stated on a swap, signed as filed.</summary>
    public decimal? UpfrontReceiptAmount { get; set; }

    [MaxLength(8)]
    public string UpfrontReceiptCurrency { get; set; }

    /// <summary>A basket component's stated value.</summary>
    public decimal? ComponentValue { get; set; }

    [MaxLength(8)]
    public string ComponentCurrency { get; set; }

    /// <summary>
    /// The contract's unrealized appreciation, negative for a loss. For a swap, a future or an FX
    /// forward this is usually all that <see cref="NportHolding.ValueUsd"/> holds.
    /// </summary>
    public decimal? UnrealizedAppreciation { get; set; }
}
