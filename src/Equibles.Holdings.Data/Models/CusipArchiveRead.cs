using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// How far the quarterly 13F archives were read for the filings that name a number. They are read
/// oldest first, so one day says which are done.
/// </summary>
public class CusipArchiveRead
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [MaxLength(9)]
    public string Cusip { get; set; }

    /// <summary>The one quarter-end whose filings are kept; null when those of every quarter are.</summary>
    public DateOnly? ReportDate { get; set; }

    /// <summary>The last day of the newest archive read.</summary>
    public DateOnly ReadThrough { get; set; }
}
