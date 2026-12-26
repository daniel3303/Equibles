using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// A European report previously matched to another copy for the same company, form and period.
/// Lists use the standing copy. Market-wide search can return this copy for its stronger match.
/// Each document still opens by its own ID.
/// </summary>
public class RepeatedReport
{
    [Key]
    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    /// <summary>The copy that stands for the report. It never has a row of its own here.</summary>
    public Guid StandingDocumentId { get; set; }
    public virtual Document StandingDocument { get; set; }

    /// <summary>
    /// The common <see cref="Models.Document.NormalizedContentVersion"/> at which the texts matched.
    /// A rewrite at that version can leave the mark intact without proving the current texts equal.
    /// Different texts at a common newer version retire the mark.
    /// </summary>
    public int ContentVersion { get; set; }
}
