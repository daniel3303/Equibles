using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

[Index(
    nameof(EquityIssuerId),
    nameof(FinancialConceptId),
    nameof(Unit),
    nameof(PeriodStart),
    nameof(PeriodEnd),
    nameof(AccessionNumber),
    nameof(DimensionsKey),
    nameof(Axis),
    IsUnique = true,
    Name = "IX_FactPresentationConflict_FactKeyAxis"
)]
[Index(nameof(DocumentId))]
[Index(nameof(EquityIssuerId), nameof(Axis))]
public class FactPresentationConflict
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; }

    public Guid EquityIssuerId { get; set; }
    public virtual EquityIssuer Issuer { get; set; }

    public Guid FinancialConceptId { get; set; }
    public virtual FinancialConcept Concept { get; set; }

    [Required]
    [MaxLength(32)]
    public string Unit { get; set; }

    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }

    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    [Required(AllowEmptyStrings = true)]
    [MaxLength(64)]
    public string DimensionsKey { get; set; }

    [Required]
    [MaxLength(256)]
    public string Axis { get; set; }

    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }
    public Guid XbrlContentId { get; set; }

    [Required]
    public string ContextId { get; set; }

    [Required]
    public string FiledMember { get; set; }

    public string PresentedMember { get; set; }
    public string PresentedLabel { get; set; }

    [Column(TypeName = "numeric")]
    public decimal FiledValue { get; set; }

    public FactPresentationConflictKind Kind { get; set; }
    public FactPresentationConflictStatus Status { get; set; }
    public FactPresentationConflictReason Reason { get; set; }
    public int RuleVersion { get; set; }
    public DateTime DetectedAt { get; set; }

    [Required]
    [Column(TypeName = "jsonb")]
    public string Evidence { get; set; }
}
