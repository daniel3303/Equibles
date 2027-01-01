using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// A single structured financial fact (one concept, one period, one unit) for a
/// company, sourced from SEC's Company Facts API or a filing's own XBRL
/// (<see cref="Source"/>). Restatements are retained as
/// separate rows discriminated by <see cref="AccessionNumber"/>; the
/// most-recently-reported value for a period is the one with the latest
/// <see cref="FiledDate"/>.
/// </summary>
// Concept-first twin of the issuer-first covering index (FinancialFactsModuleConfiguration), for the
// queries that ask about a concept across ALL companies ("has this concept any fact since <date>?").
// The issuer-first index cannot serve those: with the issuer unconstrained Postgres restarts the
// search once per distinct stock, which measured 42.6M index searches and 32s for a single
// 4,038-concept batch of the concept curation lane. Leading with FinancialConceptId makes each probe
// one range scan.
[Index(nameof(FinancialConceptId), nameof(PeriodEnd))]
[Index(nameof(EquityIssuerId), nameof(FiscalYear), nameof(FiscalPeriod))]
[Index(nameof(DocumentId))]
[Index(
    nameof(EquityIssuerId),
    nameof(FinancialConceptId),
    nameof(Unit),
    nameof(PeriodStart),
    nameof(PeriodEnd),
    nameof(AccessionNumber),
    nameof(DimensionsKey),
    IsUnique = true
)]
public class FinancialFact
{
    // Client-generated Guid key. Without DatabaseGeneratedOption.None EF marks
    // it store-generated, so FlexLabs UpsertRange omits it from the INSERT and
    // Postgres (no column default) rejects the row with a NOT NULL violation.
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public Guid FinancialConceptId { get; set; }
    public virtual FinancialConcept FinancialConcept { get; set; }

    /// <summary>
    /// Source filing, best-effort linked by accession number. Null when the
    /// filing was never ingested as a <see cref="Document"/> (the Company Facts
    /// API spans every XBRL filing; only configured doc types are stored).
    /// </summary>
    public Guid? DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>XBRL unit, e.g. <c>USD</c>, <c>USD/shares</c>, <c>shares</c>, <c>pure</c>.</summary>
    [Required]
    [MaxLength(32)]
    public string Unit { get; set; }

    public FactPeriodType PeriodType { get; set; }

    /// <summary>
    /// Period start. For <see cref="FactPeriodType.Instant"/> facts this equals
    /// <see cref="PeriodEnd"/> so the unique index stays NULL-free (Postgres
    /// treats NULLs as distinct in unique indexes).
    /// </summary>
    public DateOnly PeriodStart { get; set; }

    public DateOnly PeriodEnd { get; set; }

    /// <summary>
    /// Reported value. Unbounded <c>numeric</c> — handles both multi-trillion
    /// totals and fractional per-share amounts without precision loss.
    /// </summary>
    [Column(TypeName = "numeric")]
    public decimal Value { get; set; }

    /// <summary>
    /// The reported XBRL <c>decimals</c> attribute of <see cref="Value"/>, written with it from the
    /// same parsed fact: positive for fractional digits, negative for rounding magnitude, and
    /// <see cref="int.MaxValue"/> for <c>INF</c>. Null when unknown: the source carries no
    /// precision (the Company Facts API) or the row predates the column.
    /// </summary>
    public int? Decimals { get; set; }

    public int FiscalYear { get; set; }

    public SecFiscalPeriod FiscalPeriod { get; set; }

    /// <summary>Source form (10-K, 10-Q, 20-F, …). Reuses the SEC module's DocumentType.</summary>
    [Required]
    public DocumentType Form { get; set; }

    public DateOnly FiledDate { get; set; }

    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    /// <summary>SEC standardized frame label, e.g. <c>CY2024Q1I</c>; null if absent.</summary>
    [MaxLength(32)]
    public string Frame { get; set; }

    /// <summary>
    /// Canonical fingerprint of this fact's explicit XBRL dimensions: the empty
    /// string for the consolidated (no-dimension) context — every API-sourced
    /// fact — and a lowercase hex SHA-256 of the ordinal-sorted
    /// <c>axis=member|axis=member</c> QName pairs for dimensional facts. Part of
    /// the natural-key unique index so a segment/product/geography cut never
    /// collides with its consolidated sibling on the same concept, period and
    /// accession. Defaulted (not null) because the index must stay NULL-free —
    /// Postgres treats NULLs as distinct in unique indexes.
    /// </summary>
    [Required(AllowEmptyStrings = true)]
    [MaxLength(64)]
    public string DimensionsKey { get; set; } = string.Empty;

    /// <summary>
    /// The lane that last wrote this row. Lets a Company Facts import delete the 10-Q/10-K
    /// consolidated fills it superseded without touching extension or dimensional rows.
    /// </summary>
    public FinancialFactSource Source { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The concept whose place in an alias's order this figure takes, set only on a read model's copy:
    /// a proven revenue total read where its filing states a part under a better-ranked tag
    /// (<see cref="Statements.RevenueTotals"/>). Null for every stored fact.
    /// </summary>
    [NotMapped]
    public Guid? AliasPlaceConceptId { get; private set; }

    /// <summary>The concept an alias ranks this figure by; the figure's own tag stays <see cref="FinancialConceptId"/>.</summary>
    [NotMapped]
    public Guid AliasRankConceptId => AliasPlaceConceptId ?? FinancialConceptId;

    /// <summary>
    /// The figures a worked-out quarter was subtracted from and by, null for every stored fact. A rule
    /// that judges a figure by the filing that states it judges these instead
    /// (<see cref="Statements.ComparableRevenueTotals"/>).
    /// </summary>
    [NotMapped]
    public IReadOnlyList<FinancialFact> WorkedOutFrom { get; init; }

    /// <summary>
    /// A worked-out fourth quarter that stands on its year's own annual report, where a later one
    /// restates the year: it need not add up to the year shown beside it
    /// (<see cref="Statements.FirstFiledFourthQuarter"/>). False for every stored fact.
    /// </summary>
    [NotMapped]
    public bool AsFirstFiled { get; init; }

    /// <summary>
    /// The figure a read-model copy was re-homed from by <see cref="Restamped"/>, null for every stored
    /// fact. Lets provenance checks follow a sign-corrected figure across promotion or restamping.
    /// </summary>
    [NotMapped]
    internal FinancialFact RestampedFrom { get; private set; }

    /// <summary>What a bank's top line was added up from; null for every other figure.</summary>
    [NotMapped]
    internal Statements.BankSumParts BankParts { get; set; }

    /// <summary>
    /// The filings that prove a worked-out bank quarter whose year and quarters are dated a day apart; null for every
    /// other figure. Its last filing dates the quarter, and it stands only beside the year it was worked out from.
    /// </summary>
    [NotMapped]
    public Statements.BankPeriodMatch BankPeriods { get; init; }

    /// <summary>
    /// True for a normalized net interest copy derived from a filing's gross interest less interest expense;
    /// copied across <see cref="Restamped"/> so derived provenance survives period promotion and never looks
    /// like direct evidence.
    /// </summary>
    [NotMapped]
    internal bool IsNormalizedNetInterest { get; set; }

    /// <summary>
    /// A consolidated copy filed under another fiscal stamp, for read models that re-home a figure;
    /// a copy, never a mutation, since the source rows may be EF-tracked.
    /// </summary>
    public FinancialFact Restamped(int fiscalYear, SecFiscalPeriod fiscalPeriod) =>
        Copy(fiscalYear, fiscalPeriod, AsFirstFiled);

    /// <summary>A copy marked <see cref="AsFirstFiled"/>.</summary>
    public FinancialFact MarkedAsFirstFiled() => Copy(FiscalYear, FiscalPeriod, true);

    private FinancialFact Copy(int fiscalYear, SecFiscalPeriod fiscalPeriod, bool asFirstFiled) =>
        new()
        {
            EquityIssuerId = EquityIssuerId,
            FinancialConceptId = FinancialConceptId,
            DocumentId = DocumentId,
            Unit = Unit,
            PeriodType = PeriodType,
            PeriodStart = PeriodStart,
            PeriodEnd = PeriodEnd,
            Value = Value,
            Decimals = Decimals,
            FiscalYear = fiscalYear,
            FiscalPeriod = fiscalPeriod,
            Form = Form,
            FiledDate = FiledDate,
            AccessionNumber = AccessionNumber,
            Frame = Frame,
            DimensionsKey = DimensionsKey,
            Source = Source,
            AliasPlaceConceptId = AliasPlaceConceptId,
            WorkedOutFrom = WorkedOutFrom,
            AsFirstFiled = asFirstFiled,
            RestampedFrom = this,
            BankParts = BankParts,
            BankPeriods = BankPeriods,
            IsNormalizedNetInterest = IsNormalizedNetInterest,
        };

    /// <summary>
    /// A copy that ranks in its alias where <paramref name="conceptId"/> does, under the fiscal stamp of the
    /// figure it stands in for; never a mutation of a tracked row.
    /// </summary>
    public FinancialFact InPlaceOf(Guid conceptId, int fiscalYear, SecFiscalPeriod fiscalPeriod)
    {
        var copy = Restamped(fiscalYear, fiscalPeriod);
        copy.Id = Id;
        copy.Decimals = Decimals;
        copy.CreationTime = CreationTime;
        copy.AliasPlaceConceptId = conceptId;
        return copy;
    }

    /// <summary>
    /// Whether arithmetic over several figures gave this read-model copy its amount, as a sum of parts. Such a copy
    /// starts from one of them, so an equal amount (a part beside a zero) never shows that it is that figure.
    /// </summary>
    [NotMapped]
    internal bool HoldsComputedAmount { get; private set; }

    /// <summary>
    /// A <see cref="Restamped"/> copy to hold an amount worked out from several figures, which the caller sets. Use
    /// <see cref="Restamped"/> only where the copy still shows the figure it is made from, a proven sign included.
    /// </summary>
    public FinancialFact RestampedAsComputed(int fiscalYear, SecFiscalPeriod fiscalPeriod)
    {
        var copy = Restamped(fiscalYear, fiscalPeriod);
        copy.HoldsComputedAmount = true;
        return copy;
    }

    /// <summary>
    /// The figure this read-model copy shows, followed through the copies it was made from to the stored one, or to
    /// the first that <paramref name="isFinal"/> accepts; the fact itself where it is no copy. Null where a copy on
    /// the way holds a computed amount: no one figure states it.
    /// </summary>
    public FinancialFact Unmodified(Func<FinancialFact, bool> isFinal)
    {
        var fact = this;
        while (!isFinal(fact))
        {
            if (fact.HoldsComputedAmount)
                return null;
            if (fact.RestampedFrom is not { } origin)
                return fact;
            // A copy given another amount without being marked is no more that figure than a sum is.
            if (Math.Abs(origin.Value) != Math.Abs(fact.Value))
                return null;
            fact = origin;
        }
        return fact;
    }
}
