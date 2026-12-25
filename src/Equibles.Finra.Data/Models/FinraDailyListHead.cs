using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Equibles.Finra.Data.Models;

public class FinraDailyListHead
{
    [Key, MaxLength(64)]
    public string ScopeHash { get; set; }

    public Guid? SnapshotId { get; set; }
    public virtual FinraDailyListSnapshot Snapshot { get; set; }
    public long Generation { get; set; }
    public FinraDailyListState State { get; set; }

    [Column(TypeName = "jsonb")]
    public string PendingReconciliationsJson { get; set; }
    public DateOnly? VerifiedThrough { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
