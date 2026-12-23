using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// Ledger of SEC's Mutual Fund Prospectus Risk/Return Summary data sets. SEC merges months into
/// quarters and quarters into years, so a file name, not a period, identifies an import; a file is
/// read again when the parser version rises, and one that failed waits a day.
/// </summary>
[Index(nameof(FileName), IsUnique = true)]
public class ProspectusDataSetImport
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The archive's file name, e.g. "2026-11_rr1.zip" or "2026q3_rr1.zip".</summary>
    [Required]
    [MaxLength(64)]
    public string FileName { get; set; }

    public DateOnly PeriodStart { get; set; }

    public DateOnly PeriodEnd { get; set; }

    /// <summary>Zero until the file imports.</summary>
    public int ParserVersion { get; set; }

    /// <summary>Fee rows stored from this file, set-aside ones included.</summary>
    public int FeeCount { get; set; }

    /// <summary>Filings left out because they only propose a prospectus.</summary>
    public int ProposalCount { get; set; }

    /// <summary>Fee tables left out because their class could not be proven to belong to the tagged series.</summary>
    public int UnattributedCount { get; set; }

    public DateTime? ImportedAt { get; set; }

    /// <summary>When the last attempt failed; cleared by the next successful import.</summary>
    public DateTime? LastFailureAt { get; set; }

    [MaxLength(1024)]
    public string LastFailure { get; set; }
}
