using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// The latest comparison of one filing's stored text with its retained as-filed page, and what became of replacing
/// a damaged text from that page. The comparison itself changes no text. It speaks of the text named by <see cref="ContentId"/>, so a check whose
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

    /// <summary>Figures lost or changed in sign, those of the headings apart.</summary>
    public int LostFigures { get; set; }

    /// <summary>
    /// Headings that lost a year, a month or how long the period is. Above zero with no lost figure, the amounts
    /// are whole but a column is unnamed, or reads under another column's date.
    /// </summary>
    public int LostPeriods { get; set; }

    /// <summary>Headings that lost only other words.</summary>
    public int LostHeadings { get; set; }

    /// <summary>Rows that lost their label or another entry in words.</summary>
    public int LostLabels { get; set; }

    /// <summary>Tables that lost the words giving their amounts' scale, such as "in thousands".</summary>
    public int LostScales { get; set; }

    /// <summary>
    /// Stored tables with rows the original does not hold. With <see cref="StoredOnlyFigures"/> and
    /// <see cref="StoredOnlyLines"/> this is the gate of a rebuild: when all three are zero, text made from the
    /// original holds every figure and word the stored text has. Above zero in any, replacing the text from the
    /// original would lose content that only the stored copy holds.
    /// </summary>
    public int StoredOnlyTables { get; set; }

    /// <summary>Stored figures absent from the original, in tables that the original does hold.</summary>
    public int StoredOnlyFigures { get; set; }

    /// <summary>Other stored lines, prose or table, with words or figures the original does not hold.</summary>
    public int StoredOnlyLines { get; set; }

    /// <summary>How many findings the comparison made; <see cref="Findings"/> keeps the first of them.</summary>
    public int FindingCount { get; set; }

    /// <summary>The findings for audit: which document of the submission, table, row and figures.</summary>
    [Column(TypeName = "jsonb")]
    public string Findings { get; set; }

    /// <summary>Why nothing was compared, for <see cref="FilingTableLossOutcome.NotCompared"/>.</summary>
    [MaxLength(512)]
    public string Reason { get; set; }

    /// <summary>
    /// The size limit in bytes that kept the original from being read, or null. A higher limit reopens the filing.
    /// </summary>
    public long? SizeLimit { get; set; }

    /// <summary>
    /// Tries at these two files by this detector version without an outcome. Each is counted before the comparison
    /// starts, so one that ends the process is counted too.
    /// </summary>
    public int Attempts { get; set; }

    public DateTime CheckedAt { get; set; }

    /// <summary>The rules that last tried to replace the text this check compared; newer ones try it again.</summary>
    public int RebuildVersion { get; set; }

    /// <summary>
    /// Tries by those rules without an outcome, up to <see cref="MaxAttempts"/>. Each is saved before it starts,
    /// so one that ends the process is counted too.
    /// </summary>
    public int RebuildAttempts { get; set; }

    /// <summary>Why the compared text was left in place, or null when that was not tried or it was replaced.</summary>
    public FilingTextDeferral? Deferral { get; set; }

    [MaxLength(512)]
    public string DeferralDetail { get; set; }

    /// <summary>
    /// When the document's damaged text was last replaced from its retained page, or null. Anything read from the
    /// document before this was read from the damaged text. A later comparison of the document leaves this and the
    /// two fields below as they are.
    /// </summary>
    public DateTime? ReplacedAt { get; set; }

    /// <summary>The damaged text taken out; its file no longer exists.</summary>
    public Guid? ReplacedContentId { get; set; }

    /// <summary>The detector that had found that text damaged.</summary>
    public int? ReplacedDetectorVersion { get; set; }
}
