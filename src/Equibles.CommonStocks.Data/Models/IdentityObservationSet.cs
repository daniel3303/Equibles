using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// Every observation one accepted capture stated. Captures that state the same rows share one set,
/// so an unchanged daily file costs one capture row and still proves each member for its date.
/// Append-only, enforced by a trigger.
/// </summary>
[Index(nameof(SetHash), IsUnique = true)]
public class IdentityObservationSet
{
    public long Id { get; set; }

    /// <summary>SHA-256 over <see cref="ObservationIds"/>.</summary>
    [Required, MaxLength(64)]
    public string SetHash { get; set; }

    /// <summary>The member <see cref="IdentityObservation"/> ids, ascending and distinct.</summary>
    [Required]
    public List<long> ObservationIds { get; set; } = [];

    public int ObservationCount { get; set; }
}
