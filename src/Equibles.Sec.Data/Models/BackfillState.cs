using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One row per backfill cursor, keyed by the worker-assigned cursor name. Persists the
/// frontier and the last unfloored-rescan stamp so a process restart neither re-scans the
/// corpus to find its position nor forgets when the full rescan last ran — deploy bursts
/// would otherwise repeat the minutes-long corpus scan on every boot, or dodge the daily
/// backstop indefinitely. A worker that runs its cycle through a step ledger also keeps one
/// row per step and one for its round here; those use the nullable step columns only.
/// </summary>
public class BackfillState
{
    [Key]
    [MaxLength(100)]
    public string Name { get; set; }

    /// <summary>Backfill frontier (mirrors BackfillCursor.Floor); null until a batch advances it.</summary>
    public DateTime? Floor { get; set; }

    /// <summary>When the last unfloored full rescan started; null until the first one runs.</summary>
    public DateTime? LastFullRescanAt { get; set; }

    /// <summary>When the step, or the worker's round, last began.</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>
    /// When the step, or the worker's round, last ran to its end; null again once a changed
    /// input makes the step outstanding.
    /// </summary>
    public DateTime? FinishedAt { get; set; }

    /// <summary>Where the step resumes, in the step's own notation; null starts from the top.</summary>
    public string Place { get; set; }

    /// <summary>The version of the inputs the step last worked on; a place is valid for this version only.</summary>
    [MaxLength(200)]
    public string InputVersion { get; set; }

    /// <summary>Failed attempts in a row within the current round; null after a success.</summary>
    public int? Failures { get; set; }

    /// <summary>No attempt before this time; null when the step is not backing off.</summary>
    public DateTime? RetryAt { get; set; }
}
