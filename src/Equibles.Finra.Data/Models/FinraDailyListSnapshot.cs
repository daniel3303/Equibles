using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Equibles.Finra.Data.Models;

public class FinraDailyListSnapshot
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(64)]
    public string ScopeHash { get; set; }

    public DateOnly? FromDate { get; set; }
    public DateOnly? ThroughDate { get; set; }
    public string Revision { get; set; }
    public DateTimeOffset RetrievedAt { get; set; }
    public int SourceTotal { get; set; }
    public int ReceivedTotal { get; set; }

    [Required, Column(TypeName = "jsonb")]
    public string PageManifestJson { get; set; }

    [Required, MaxLength(64)]
    public string Digest { get; set; }

    public FinraDailyListState State { get; set; }
    public Guid? SupersedesId { get; set; }
    public virtual ICollection<FinraDailyListEntry> Entries { get; set; } = [];
}
