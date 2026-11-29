using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.GovernmentContracts.Data.Models;

/// <summary>
/// One prime contractor's subcontractor in one federal fiscal year, counted from the subaward
/// reports prime contractors file under the federal transparency act, as USAspending.gov
/// publishes them. Each fiscal year is rebuilt whole from its download, since reports arrive
/// for months after the work they describe. Both parties are stored as the reports name them;
/// either may also resolve to a listed company (<see cref="GovernmentSubcontractParty"/>).
/// </summary>
[Index(nameof(FiscalYear), nameof(PrimeUei), nameof(SubcontractorUei), IsUnique = true)]
[Index(nameof(PrimeEquityIssuerId))]
[Index(nameof(SubcontractorEquityIssuerId))]
[Index(nameof(PrimeUei))]
[Index(nameof(SubcontractorUei))]
public class GovernmentSubcontract
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The federal fiscal year the reports' action dates fall in: 2025 runs from October 2024 to September 2025.</summary>
    public int FiscalYear { get; set; }

    /// <summary>The prime contractor's SAM unique entity id.</summary>
    [Required]
    [MaxLength(12)]
    public string PrimeUei { get; set; }

    [Required]
    [MaxLength(512)]
    public string PrimeName { get; set; }

    /// <summary>The listed company the prime contractor resolved to, copied from its party row; null while it names none.</summary>
    public Guid? PrimeEquityIssuerId { get; set; }

    /// <summary>The subcontractor's SAM unique entity id.</summary>
    [Required]
    [MaxLength(12)]
    public string SubcontractorUei { get; set; }

    [Required]
    [MaxLength(512)]
    public string SubcontractorName { get; set; }

    /// <summary>The listed company the subcontractor resolved to, copied from its party row; null while it names none.</summary>
    public Guid? SubcontractorEquityIssuerId { get; set; }

    /// <summary>How many subaward reports name this pair in the fiscal year.</summary>
    public int ReportCount { get; set; }

    public DateOnly FirstActionDate { get; set; }

    public DateOnly LastActionDate { get; set; }

    /// <summary>
    /// USAspending's identifier of the prime award the newest report sits under; its award page
    /// lists the subawards, so it is the record a reader can check the pair against.
    /// </summary>
    [MaxLength(128)]
    public string LatestPrimeAwardKey { get; set; }

    /// <summary>The agency that awarded that prime award.</summary>
    [MaxLength(256)]
    public string LatestAwardingAgency { get; set; }

    // The newest report's description of the subcontracted work; free-form and occasionally long.
    public string LatestDescription { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
