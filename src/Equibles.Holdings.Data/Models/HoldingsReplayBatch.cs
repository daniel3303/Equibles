using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// A batch of CUSIP conversions whose holdings one replay of all archives brings in, instead of one
/// queued filing after another. While it is open the rescan requests made since it began are held.
/// </summary>
public class HoldingsReplayBatch
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>What the batch converts, as its opener names it; the opener knows its own batch by it.</summary>
    [Required]
    [MaxLength(128)]
    public string Cause { get; set; }

    public HoldingsReplayBatchPhase Phase { get; set; }

    /// <summary>When the batch began. The next one is counted from here, since the replay's marker is deleted when it is read.</summary>
    public DateTime StartedAt { get; set; }

    /// <summary>
    /// The time limit of an open batch. Past it the row holds nothing, whatever its phase still
    /// says: the phase turns when the worker reports the expiry.
    /// </summary>
    public DateTime ExpiresAt { get; set; }

    public DateTime? ClosedAt { get; set; }

    /// <summary>When the worker took the marker and reopened every archive.</summary>
    public DateTime? ReplayStartedAt { get; set; }

    /// <summary>
    /// When the walk that followed had asked for every archive and the newer filings were reopened.
    /// An archive that failed in it is asked for again in the next round.
    /// </summary>
    public DateTime? ReplayEndedAt { get; set; }

    /// <summary>Issuers converted so far, as the opener counts them.</summary>
    public int Issuers { get; set; }

    /// <summary>Numbers converted so far, as the opener counts them.</summary>
    public int Numbers { get; set; }

    /// <summary>Filings that name the numbers, as the opener states them.</summary>
    public int FilingsOwed { get; set; }

    /// <summary>The rescan requests the batch held when it closed or expired.</summary>
    public int RequestsHeld { get; set; }
}
