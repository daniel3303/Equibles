using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.Data.Models;

/// <summary>
/// Tracks per-listing FINRA dataset coverage and any owed backfill range under the stable
/// whole-universe partition marker so directory churn never invalidates completed dates.
/// </summary>
[PrimaryKey(nameof(Dataset), nameof(EquityListingId), nameof(SourceTicker))]
[Index(nameof(Dataset), nameof(OwedSince))]
public class FinraListingCoverage
{
    [Required]
    [MaxLength(64)]
    public string Dataset { get; set; }

    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    [Required]
    [MaxLength(32)]
    public string SourceTicker { get; set; }

    public DateOnly? OwedFrom { get; set; }

    public DateOnly? OwedThrough { get; set; }

    public DateTime? OwedSince { get; set; }

    public DateTime? AbsentSince { get; set; }

    public DateOnly? LastConflictDate { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
