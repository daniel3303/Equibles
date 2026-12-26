using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// A fact refused at ingestion: a balance its own filings prove impossible
/// (<see cref="Statements.BalanceSheetEvaluator"/>) or most other filings outvote the scale of, a European report's
/// per-share figure stated a thousand or a million times too large (<see cref="Statements.PerShareScaleRule"/>), or one
/// stored from a text the reader refuses (<see cref="Statements.UnreadableFigureRule"/>). One row per reason. Holds the whole refused fact, so the refusal can be reproduced and, when later evidence lifts every
/// reason, the fact restored, after the fact itself is gone.
/// </summary>
/// <remarks>
/// The rows of <see cref="Statements.PrintedMoneyScaleRule"/> refuse nothing: each is a verdict on a whole report, held
/// by one of its stored facts. Whoever lists or counts refusals leaves that rule out.
/// </remarks>
[Index(
    nameof(EquityIssuerId),
    nameof(FinancialConceptId),
    nameof(Unit),
    nameof(PeriodStart),
    nameof(PeriodEnd),
    nameof(AccessionNumber),
    nameof(DimensionsKey),
    nameof(Rule),
    IsUnique = true
)]
public class FinancialFactRefusal
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public Guid FinancialConceptId { get; set; }
    public virtual FinancialConcept FinancialConcept { get; set; }

    /// <summary>The refused fact's filing document, when one was linked; kept without a foreign key.</summary>
    public Guid? DocumentId { get; set; }

    [Required]
    [MaxLength(32)]
    public string Unit { get; set; }

    public FactPeriodType PeriodType { get; set; }

    public DateOnly PeriodStart { get; set; }

    public DateOnly PeriodEnd { get; set; }

    [Column(TypeName = "numeric")]
    public decimal Value { get; set; }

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

    /// <summary>
    /// The <see cref="Statements.BalanceSheetRule"/>, <see cref="Statements.PerShareScaleRule"/> or
    /// <see cref="Statements.UnreadableFigureRule"/> that refused it, or the <see cref="Statements.PrintedMoneyScaleRule"/>
    /// that only judged its report, by name. Each rule's gate reads and lifts its own rows only.
    /// </summary>
    [Required]
    [MaxLength(64)]
    public string Rule { get; set; }

    /// <summary>
    /// The refused fact and the facts it was judged against, as JSON: accession, date, concept, unit, source and
    /// value of each, and for a vote the dates it was lost on and the filings on each side.
    /// </summary>
    [Required]
    [Column(TypeName = "jsonb")]
    public string Evidence { get; set; }

    public int EvaluatorVersion { get; set; }

    public DateTime RefusedAt { get; set; }

    /// <summary>The fact as it would be stored.</summary>
    public FinancialFact ToFact() =>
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
