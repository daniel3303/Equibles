using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// A stretch of a filing's stored text that belongs to one of the funds the filing covers. Positions are those of the
/// text, as on <see cref="Chunks.Chunk"/>, and a chunk can cross a boundary. Text in no section is shared by the
/// filing's funds or could not be told apart. Sections speak of the current text only: replacing it drops them, and
/// they are found again when the new text is chunked.
/// </summary>
[Index(nameof(DocumentId), nameof(StartPosition), IsUnique = true)]
[Index(nameof(SeriesId), nameof(DocumentId))]
public class DocumentFundSection
{
    // No value here: a row that joins a stored document with its id already set would be saved as an update.
    public Guid Id { get; set; }

    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    [Required, MaxLength(DocumentFundSeries.SeriesIdMaxLength)]
    public string SeriesId { get; set; }

    /// <summary>Where the section starts in the stored text.</summary>
    public int StartPosition { get; set; }

    /// <summary>Where it ends: the first position after it.</summary>
    public int EndPosition { get; set; }
}
