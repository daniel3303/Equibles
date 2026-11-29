using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Equibles.GovernmentContracts.Data.Models;

/// <summary>
/// Where one federal fiscal year of subaward reports stands: the download USAspending is
/// generating for it, and when its pairs were last rebuilt. A download takes minutes to hours
/// to generate, so the request outlives a worker cycle and a restart.
/// </summary>
public class GovernmentSubcontractScan
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int FiscalYear { get; set; }

    /// <summary>The download requested and not yet read; null when none is pending.</summary>
    [MaxLength(256)]
    public string PendingFileName { get; set; }

    [MaxLength(512)]
    public string PendingFileUrl { get; set; }

    public DateTime? RequestedAt { get; set; }

    /// <summary>When the fiscal year's pairs were last rebuilt from a finished download.</summary>
    public DateTime? ImportedAt { get; set; }

    /// <summary>How many reports that download held.</summary>
    public int ReportCount { get; set; }
}
