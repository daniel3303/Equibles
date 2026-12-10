using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// One summation-item arc an ESEF report's calculation linkbase states: within one role, the child concept adds
/// its value times <see cref="Weight"/> to the parent's total. Kept per report, because a filer may restructure
/// its statements from one year to the next.
/// </summary>
[Index(
    nameof(DocumentId),
    nameof(Role),
    nameof(ParentConceptId),
    nameof(ChildConceptId),
    IsUnique = true
)]
[Index(nameof(ParentConceptId))]
[Index(nameof(ChildConceptId))]
public class FinancialConceptCalculation
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>The calculation link's role URI, which scopes the arc to one statement or note.</summary>
    [Required]
    [MaxLength(512)]
    public string Role { get; set; }

    /// <summary>The concept whose value the children sum to.</summary>
    public Guid ParentConceptId { get; set; }
    public virtual FinancialConcept ParentConcept { get; set; }

    public Guid ChildConceptId { get; set; }
    public virtual FinancialConcept ChildConcept { get; set; }

    public decimal Weight { get; set; }
}
