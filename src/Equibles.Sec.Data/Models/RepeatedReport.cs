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
    /// The newest <see cref="Models.Document.NormalizedContentVersion"/> among the copies when their texts
    /// were found equal. The row outlives a rewrite of one copy; it goes only once both texts were written
    /// by a version after this one and differ.
    /// </summary>
    public int ContentVersion { get; set; }
}
