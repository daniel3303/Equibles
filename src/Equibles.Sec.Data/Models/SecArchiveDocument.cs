using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>Archive provenance and the durable send state for a committed document.</summary>
[Index(nameof(AccessionNumber), IsUnique = true)]
public class SecArchiveDocument
{
    [Key]
    public Guid DocumentId { get; set; }
    public virtual Document Document { get; set; }

    [Required, MaxLength(20)]
    public string AccessionNumber { get; set; }

    [Required, MaxLength(10)]
    public string FilerCik { get; set; }

    [Required, MaxLength(32)]
    public string Form { get; set; }

    public DateOnly FilingDate { get; set; }

    public DateTime? SentAt { get; set; }
}
