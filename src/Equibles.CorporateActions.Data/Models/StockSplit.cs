using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.Data.Models;

/// <summary>
/// An as-reported corporate-action stock split for a <see cref="Issuer"/>.
/// The ratio is expressed as <see cref="Numerator"/>:<see cref="Denominator"/>
/// (e.g. 10:1 is a forward split, 1:12 is a reverse split).
/// <see cref="PriceAdjustmentAppliedTime"/> is the idempotency marker for the price
/// back-adjustment pass. The marker is applied only when its UTC date is after the effective
/// date; null or older legacy markers remain pending.
/// </summary>
[Index(nameof(PriceAdjustmentAppliedTime))]
public class StockSplit
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    // Null retains historical evidence whose exact source listing cannot be proved.
    public Guid? EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    /// <summary>
    /// The exact listed ticker whose price series produced this issuer-level action. The price
    /// reconciliation lane uses it instead of whichever symbol is primary later. Null preserves
    /// rows captured before exact series attribution existed, including by the old worker during a
    /// rolling upgrade; those rows stay pending until a new exact series observation labels them.
    /// </summary>
    [MaxLength(32)]
    public string PriceSeriesTicker { get; set; }

    public DateOnly EffectiveDate { get; set; }

    public decimal Numerator { get; set; }

    public decimal Denominator { get; set; }

    public StockSplitSource Source { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;

    public DateTime? PriceAdjustmentAppliedTime { get; set; }

    /// <summary>What the issuer's own share counts say about this ratio; null when they cannot tell.</summary>
    public StockSplitShareCountEvidence? ShareCountEvidence { get; set; }

    /// <summary>The as-of date of the post-event cover-page count that decided the evidence.</summary>
    public DateOnly? ShareCountEvidenceAsOf { get; set; }

    public DateTime? ShareCountEvidenceTime { get; set; }

    /// <summary>
    /// Whether the issuer's own comparatives restated per-share figures by this ratio; null when they
    /// cannot tell. Only financial facts follow it: a depositary ratio change leaves earnings per
    /// ordinary share alone and still halves a holder's units.
    /// </summary>
    public StockSplitPerShareEvidence? PerShareEvidence { get; set; }

    /// <summary>The filing date of the last comparative that decided the per-share evidence.</summary>
    public DateOnly? PerShareEvidenceAsOf { get; set; }

    public DateTime? PerShareEvidenceTime { get; set; }

    /// <summary>
    /// True when the issuer's own report gives the ratio to its depositary receipts alone and its figures are per
    /// share, false when the ratio is of its shares or its figures are per receipt; null while nobody knows. A host
    /// that reads the reports writes it, and a verdict measured on the issuer's figures outweighs it.
    /// </summary>
    public bool? DepositaryRatioOnly { get; set; }

    /// <summary>
    /// Whether the listing's stored closes run through this split on one basis; null while nobody
    /// judged them as they are now. The database clears it, with its days and its time, when this split
    /// is revised or another split of the listing enters or leaves those days. A host that judges closes
    /// clears it itself in every transaction that changes one, because a trigger on daily bars would make
    /// each rewrite of a history about a third slower.
    /// </summary>
    public StockSplitPriceHistoryEvidence? PriceHistoryEvidence { get; set; }

    /// <summary>
    /// The first day the evidence covers: the previous split's day when it reaches back that far,
    /// otherwise the first session it rests on.
    /// </summary>
    public DateOnly? PriceHistoryEvidenceFrom { get; set; }

    public DateOnly? PriceHistoryEvidenceTo { get; set; }

    /// <summary>
    /// When the evidence was recorded. A judge sets it with the two days and no verdict before it reads
    /// the closes, and records the verdict only while it still stands: a write in between cleared it.
    /// </summary>
    public DateTime? PriceHistoryEvidenceTime { get; set; }

    /// <summary>
    /// Mirrors the revision trigger: a changed event definition needs another price reconciliation
    /// and every evidence verdict.
    /// </summary>
    public void InvalidateRevisedDefinition()
    {
        PriceAdjustmentAppliedTime = null;
        ShareCountEvidence = null;
        ShareCountEvidenceAsOf = null;
        ShareCountEvidenceTime = null;
        PerShareEvidence = null;
        PerShareEvidenceAsOf = null;
        PerShareEvidenceTime = null;
        DepositaryRatioOnly = null;
        PriceHistoryEvidence = null;
        PriceHistoryEvidenceFrom = null;
        PriceHistoryEvidenceTo = null;
        PriceHistoryEvidenceTime = null;
    }

    /// <summary>
    /// True only when reconciliation ran on a UTC date after the effective date. Older workers
    /// could stamp announced future splits before the provider history incorporated them.
    /// </summary>
    public bool IsPriceAdjustmentApplied()
    {
        return PriceAdjustmentAppliedTime != null
            && DateOnly.FromDateTime(PriceAdjustmentAppliedTime.Value) > EffectiveDate;
    }

    /// <summary>
    /// True when the stored closes of <paramref name="listingId"/> were judged to run through this split
    /// on one basis, from <see cref="PriceHistoryEvidenceFrom"/> on.
    /// </summary>
    public bool HasContinuousPriceHistory(Guid listingId)
    {
        return EquityListingId == listingId
            && PriceHistoryEvidence == StockSplitPriceHistoryEvidence.Continuous
            && PriceHistoryEvidenceFrom != null;
    }
}
