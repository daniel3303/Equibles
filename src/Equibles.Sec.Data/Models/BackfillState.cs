using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// One row per named backfill. Embedding workers persist the frontier and the last completed
/// walk. Workers using a step ledger keep their round in the nullable round columns.
/// </summary>
public class BackfillState
{
    [Key]
    [MaxLength(100)]
    public string Name { get; set; }

    /// <summary>Backfill frontier, initialized on the first embedding walk.</summary>
    public DateTime? Floor { get; set; }

    /// <summary>Last scan timestamp. Embedding workers stamp completion.</summary>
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
