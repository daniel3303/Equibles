using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// The anchor lane's record of one ESEF report: the version that last read its package taxonomy (labels and
/// <see cref="FinancialConceptAnchor"/> and <see cref="FinancialConceptCalculation"/> rows), and the failed tries since.
/// </summary>
[Index(nameof(Version))]
public class EsefTaxonomyRead
{
    [Key]
    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>The lane version of the last successful read; 0 before any.</summary>
    public int Version { get; set; }

    /// <summary>Ordered profit or loss concepts and labels from the package, when identified.</summary>
    [Column(TypeName = "jsonb")]
    public string IncomePresentation { get; set; }

    public int Attempts { get; set; }

    public DateTime? ReadAt { get; set; }

    public DateTime? NextAttemptAt { get; set; }

    [MaxLength(300)]
    public string Failure { get; set; }
}
