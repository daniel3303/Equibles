using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// A stored European report whose text is that of another stored copy of the same company, form and
/// period. Lists, searches and alerts show the standing copy only; this one still opens by its id.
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
    /// The older <see cref="Models.Document.NormalizedContentVersion"/> of the two copies when they were
    /// found to be one report. The row outlives a rewrite of one copy; the texts are compared again only
    /// once one version, newer than this, wrote both, and the row goes if they then differ.
    /// </summary>
    public int ContentVersion { get; set; }
}
