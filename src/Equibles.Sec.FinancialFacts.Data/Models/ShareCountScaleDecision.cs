using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// One decision on the scale of a filed share count: the fact as it was filed, whole, so it can be restored after the
/// stored one is corrected or removed, what proved it, and the days it was supported (<see cref="KnownFrom"/> to
/// <see cref="KnownUntil"/>). A fact has one for each stretch of days later filings changed it, and is read as filed on
/// the days between. The stored fact follows the one with no last day.
/// </summary>
/// <remarks>
/// Two clocks: the days above are the filings' own, and <see cref="DecidedAt"/> and <see cref="EndedAt"/> are this
/// table's. A decision is never rewritten: a judgement that comes out otherwise, or an undo, ends it and stands beside it.
/// It is a table of its own rather than more rows of <see cref="FinancialFactRefusal"/>: that one keeps a single row per
/// fact and rule and forgets what it replaces, and a history is what a view of the past reads.
/// </remarks>
public class ShareCountScaleDecision
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public Guid FinancialConceptId { get; set; }
    public virtual FinancialConcept FinancialConcept { get; set; }

    /// <summary>The fact's filing document, when one was linked; kept without a foreign key.</summary>
    public Guid? DocumentId { get; set; }

    [Required]
    [MaxLength(32)]
    public string Unit { get; set; }

    public FactPeriodType PeriodType { get; set; }

    public DateOnly PeriodStart { get; set; }

    public DateOnly PeriodEnd { get; set; }

    /// <summary>The count as filed.</summary>
    [Column(TypeName = "numeric")]
    public decimal FiledValue { get; set; }

    /// <summary>The precision filed with it; see <see cref="FinancialFact.Decimals"/>.</summary>
    public int? FiledDecimals { get; set; }

    public int FiscalYear { get; set; }

    public SecFiscalPeriod FiscalPeriod { get; set; }

    [Required]
    public DocumentType Form { get; set; }

    public DateOnly FiledDate { get; set; }

    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    [MaxLength(32)]
    public string Frame { get; set; }

    [Required(AllowEmptyStrings = true)]
    [MaxLength(64)]
    public string DimensionsKey { get; set; } = string.Empty;

    public FinancialFactSource Source { get; set; }

    public ShareCountFamily Family { get; set; }

    public ShareCountScaleOutcome Outcome { get; set; }

    public ShareCountScaleReason Reason { get; set; }

    /// <summary>
    /// What the filed count is multiplied by: a thousand, a million, or one over either. Null where the proofs disagree on
    /// it or nothing speaks against the count any more.
    /// </summary>
    [Column(TypeName = "numeric")]
    public decimal? Factor { get; set; }

    /// <summary>The count at its proven scale; null unless it is read at one.</summary>
    [Column(TypeName = "numeric")]
    public decimal? ProvenValue { get; set; }

    /// <summary>
    /// Everything the verdict was worked out from on <see cref="KnownFrom"/>, as JSON: each proof, the guard, the figures it
    /// was chosen from, what supports the count as filed and the recorded splits. Each figure has its accession, date filed,
    /// tag, unit, period, value and filed precision, and none was filed later.
    /// </summary>
    [Required]
    [Column(TypeName = "jsonb")]
    public string Evidence { get; set; }

    public int RuleVersion { get; set; }

    /// <summary>The first day on which what had been filed supports it. No view of an earlier day sees it.</summary>
    public DateOnly KnownFrom { get; set; }

    /// <summary>The day a later filing or split changed it, which no longer sees it; null for the current one.</summary>
    public DateOnly? KnownUntil { get; set; }

    public DateTime DecidedAt { get; set; }

    /// <summary>When a later judgement or an undo ended it; null while it stands.</summary>
    public DateTime? EndedAt { get; set; }

    public bool IsKnownOn(DateOnly day) =>
        KnownFrom <= day && (KnownUntil == null || day < KnownUntil);

    /// <summary>
    /// The count a view of <paramref name="day"/> shows, given the standing decisions of one fact: null where it was
    /// refused, and <paramref name="filed"/> where it was left as filed or none was known.
    /// </summary>
    public static decimal? ValueOn(
        IEnumerable<ShareCountScaleDecision> decisions,
        decimal filed,
        DateOnly day
    ) =>
        decisions.FirstOrDefault(row => row.EndedAt == null && row.IsKnownOn(day)) is { } known
        && known.Outcome != ShareCountScaleOutcome.AsFiled
            ? known.ProvenValue
            : filed;

    /// <summary>The fact as filed.</summary>
    public FinancialFact ToFiledFact() =>
        new()
        {
            EquityIssuerId = EquityIssuerId,
            FinancialConceptId = FinancialConceptId,
            DocumentId = DocumentId,
            Unit = Unit,
            PeriodType = PeriodType,
            PeriodStart = PeriodStart,
            PeriodEnd = PeriodEnd,
            Value = FiledValue,
            Decimals = FiledDecimals,
            FiscalYear = FiscalYear,
            FiscalPeriod = FiscalPeriod,
            Form = Form,
            FiledDate = FiledDate,
            AccessionNumber = AccessionNumber,
            Frame = Frame,
            DimensionsKey = DimensionsKey,
            Source = Source,
        };
}
