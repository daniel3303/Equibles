using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One registrant a downloaded submission's header names, under the role the header states. It is
/// evidence about the filing, not ownership: the CIK need not belong to a stored issuer, and a row
/// never means the filing's content is held.
/// </summary>
[Index(
    nameof(AccessionNumber),
    nameof(Role),
    nameof(Cik),
    nameof(BlockOrdinal),
    IsUnique = true
)]
[Index(nameof(Cik), nameof(FilingDate))]
public class SecSubmissionParty
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(20)]
    public string AccessionNumber { get; set; }

    public SecSubmissionPartyRole Role { get; set; }

    /// <summary>Without padding, as <see cref="SecArchiveDocument.FilerCik"/> is.</summary>
    [Required, MaxLength(10)]
    public string Cik { get; set; }

    /// <summary>The block's position among the header's party blocks, from zero.</summary>
    public int BlockOrdinal { get; set; }

    [MaxLength(256)]
    public string ConformedName { get; set; }

    [MaxLength(32)]
    public string FileNumber { get; set; }

    public DateOnly FilingDate { get; set; }

    [Required, MaxLength(32)]
    public string Form { get; set; }

    /// <summary>The submission the header was read from.</summary>
    [Required, MaxLength(256)]
    public string HeaderSource { get; set; }

    /// <summary>SHA-256 of the header text.</summary>
    [Required, MaxLength(64)]
    public string EvidenceDigest { get; set; }
}
