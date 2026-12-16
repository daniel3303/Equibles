using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// The latest comparison of one filing's stored text with its retained as-filed page. It is a record only: the
/// comparison changes no text. It speaks of the text named by <see cref="ContentId"/>, so a check whose
/// <see cref="ContentId"/> is no longer the document's says nothing about the text stored now.
/// </summary>
[Index(nameof(DocumentId), IsUnique = true)]
[Index(nameof(DetectorVersion), nameof(Outcome))]
public class FilingTableLossCheck
{
    /// <summary>Retry ceiling for <see cref="Attempts"/>.</summary>
    public const int MaxAttempts = 5;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>The detector that made the comparison; a newer one compares the filing again.</summary>
    public int DetectorVersion { get; set; }

    /// <summary>The stored text compared (<see cref="Document.ContentId"/> at that time).</summary>
    public Guid ContentId { get; set; }

    /// <summary>The retained page compared (<see cref="Document.AsFiledHtmlContentId"/> at that time).</summary>
    public Guid OriginalContentId { get; set; }

    public FilingTableLossOutcome Outcome { get; set; }

    /// <summary>Tables with figures in the original.</summary>
    public int Tables { get; set; }

    public int AffectedTables { get; set; }

    /// <summary>Figures lost from the tables' rows, those of their headings apart.</summary>
    public int LostFigures { get; set; }

    /// <summary>
    /// Heading rows that lost a period, a year or other words. Above zero with no lost figure, the amounts are
    /// whole but a column is unnamed, or reads under another column's date.
    /// </summary>
    public int LostHeadings { get; set; }

    /// <summary>
    /// Stored tables the original does not hold. Above zero, rebuilding the text from the original would lose them.
    /// </summary>
    public int StoredOnlyTables { get; set; }

    /// <summary>How many findings the comparison made; <see cref="Findings"/> keeps the first of them.</summary>
    public int FindingCount { get; set; }

    /// <summary>The findings for audit: which document of the submission, table, row and figures.</summary>
    [Column(TypeName = "jsonb")]
    public string Findings { get; set; }

    /// <summary>Why nothing was compared, for <see cref="FilingTableLossOutcome.NotCompared"/>.</summary>
    [MaxLength(512)]
    public string Reason { get; set; }

    /// <summary>Failed tries at this text by this detector version.</summary>
    public int Attempts { get; set; }

    public DateTime CheckedAt { get; set; }
}
