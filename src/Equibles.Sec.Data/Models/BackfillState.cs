using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One row per backfill cursor, keyed by the worker-assigned cursor name. Persists the
/// frontier and the last unfloored-rescan stamp so a process restart neither re-scans the
/// corpus to find its position nor forgets when the full rescan last ran — deploy bursts
/// would otherwise repeat the minutes-long corpus scan on every boot, or dodge the daily
/// backstop indefinitely. A worker that runs its cycle through a step ledger also keeps its
/// round here, in one row named after the worker; that row uses the nullable round columns only.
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

    /// <summary>The worker's current or last round.</summary>
    public Guid? RoundId { get; set; }

    /// <summary>The run that loaded the round last. Only that run may write this row.</summary>
    public Guid? RunToken { get; set; }

    /// <summary>When the round began.</summary>
    public DateTime? StartedAt { get; set; }

    /// <summary>When the round closed; null while it is open.</summary>
    public DateTime? FinishedAt { get; set; }

    /// <summary>The step to run next; null once the round is closed.</summary>
    [MaxLength(100)]
    public string Step { get; set; }

    /// <summary>Failed attempts of <see cref="Step"/> in this round; null without one.</summary>
    public int? Failures { get; set; }

    /// <summary>No attempt at <see cref="Step"/> before this time; null when it is not waiting.</summary>
    public DateTime? RetryAt { get; set; }

    /// <summary>JSON object: where each step resumes, in the step's own notation.</summary>
    public string Places { get; set; }

    /// <summary>JSON array: the steps this round has finished.</summary>
    public string Finished { get; set; }

    /// <summary>JSON object: the steps this round went without, each with the reason.</summary>
    public string Unfinished { get; set; }
}
