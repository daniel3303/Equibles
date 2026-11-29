using System.ComponentModel.DataAnnotations.Schema;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// One ESMA wider-narrower anchor an ESEF report states for one of the filer's own
/// (<c>FactTaxonomy.Custom</c>) concepts: an IFRS concept it is narrower or wider than. Kept per report,
/// because a filer may anchor the same concept differently from one year to the next.
/// </summary>
[Index(
    nameof(DocumentId),
    nameof(FinancialConceptId),
    nameof(IfrsConceptId),
    nameof(IfrsIsWider),
    IsUnique = true
)]
[Index(nameof(FinancialConceptId))]
[Index(nameof(IfrsConceptId))]
public class FinancialConceptAnchor
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>The filer's concept.</summary>
    public Guid FinancialConceptId { get; set; }
    public virtual FinancialConcept FinancialConcept { get; set; }

    public Guid IfrsConceptId { get; set; }
    public virtual FinancialConcept IfrsConcept { get; set; }

    /// <summary>True when the IFRS concept is the wider one, so the filer's concept is a part of it.</summary>
    public bool IfrsIsWider { get; set; }
}
