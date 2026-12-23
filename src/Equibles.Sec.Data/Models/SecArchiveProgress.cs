using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// Durable progress of one archive selection: one CIK over one fixed window of filing dates. It
/// never stands in for <see cref="CompanyFilingSyncState"/>, which records a full enumeration.
/// </summary>
[Index(nameof(CallerScope), nameof(SelectionKey), IsUnique = true)]
[Index(nameof(CallerScope), nameof(NextAttemptAt), nameof(LeaseExpiresAt))]
public class SecArchiveProgress
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The host's name for the work this selection belongs to.</summary>
    [Required, MaxLength(64)]
    public string CallerScope { get; set; }

    /// <summary>The host's stable name for the selection within its scope.</summary>
    [Required, MaxLength(128)]
    public string SelectionKey { get; set; }

    [Required, MaxLength(10)]
    public string Cik { get; set; }

    public int SelectionVersion { get; set; }

    /// <summary>Digest of every restriction. Another selection under the same key is refused.</summary>
    [Required, MaxLength(64)]
    public string SelectionDigest { get; set; }

    public DateOnly FiledFrom { get; set; }
    public DateOnly FiledThrough { get; set; }

    /// <summary>The serialized checkpoint, which holds the exact ledger of gaps; null before the first save.</summary>
    public string Checkpoint { get; set; }

    public SecArchivePhase Phase { get; set; }

    /// <summary>When the selection is due; null when nothing is left to do without being asked.</summary>
    public DateTime? NextAttemptAt { get; set; }

    /// <summary>Slices that failed as a whole since the last one that did not.</summary>
    public int ConsecutiveFailures { get; set; }

    /// <summary>The current claim. A write carrying another token is a stale writer's and is refused.</summary>
    public Guid? LeaseToken { get; set; }
    public DateTime? LeaseExpiresAt { get; set; }

    public DateTime? LastProgressAt { get; set; }

    /// <summary>When the listing and the content of every selected filing were last proven complete.</summary>
    public DateTime? LastVerifiedAt { get; set; }

    public int SelectedCount { get; set; }
    public int VerifiedCount { get; set; }
    public int AssociationOnlyCount { get; set; }
    public int UnresolvedCount { get; set; }
    public int AwaitingChunksCount { get; set; }
}
