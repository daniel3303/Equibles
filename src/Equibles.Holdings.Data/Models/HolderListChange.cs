using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// An append-only log the database writes when a holder list input commits: statement triggers
/// add one row per table-wide key per transaction, or per issuer key per statement, so a key's
/// digest (the sum of its weights) moves exactly when such a write commits. Compaction folds a
/// key's rows into one without changing the sum.
/// </summary>
[Index(nameof(Key), nameof(Weight))]
public class HolderListChange
{
    public long Id { get; set; }

    [Required, MaxLength(128)]
    public string Key { get; set; }

    public long Weight { get; set; }
}
