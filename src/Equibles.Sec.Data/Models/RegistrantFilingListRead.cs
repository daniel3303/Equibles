using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// The filing dates the verdicts on unrecorded CUSIPs need of one registrant's list on EDGAR, read
/// back to its first filing. It is kept by CIK, so an issuer that gains one is not taken as read.
/// </summary>
public class RegistrantFilingListRead
{
    /// <summary>Without leading zeros.</summary>
    [Key]
    [MaxLength(16)]
    public string Cik { get; set; }

    public DateTime AttemptedAt { get; set; }

    /// <summary>The last filing day covered; null while no read succeeded.</summary>
    public DateOnly? ReadThrough { get; set; }

    /// <summary>Every 8-K, notices of a succession included.</summary>
    public List<DateOnly> EightKs { get; set; } = [];

    /// <summary>The 8-Ks that report Item 1.03, bankruptcy or receivership.</summary>
    public List<DateOnly> Bankruptcies { get; set; } = [];

    /// <summary>Forms 8-K12B and 8-K12G3.</summary>
    public List<DateOnly> SuccessionNotices { get; set; } = [];

    /// <summary>Forms 25 and 15, which end a listing or a registration.</summary>
    public List<DateOnly> Exits { get; set; } = [];

    /// <summary>The first annual or quarterly report; null when there is none.</summary>
    public DateOnly? FirstPeriodicOn { get; set; }
}
