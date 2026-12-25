using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.Data.Models;

[Index(nameof(SnapshotId), nameof(OtcDailyListId), nameof(PayloadDigest), IsUnique = true)]
[Index(nameof(OldSymbol), nameof(ExDate))]
[Index(nameof(NewSymbol), nameof(ExDate))]
[Index(nameof(DividendMasterId), nameof(PublishedAt))]
public class FinraDailyListEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SnapshotId { get; set; }

    [Required]
    public string OtcDailyListId { get; set; }

    public string DividendMasterId { get; set; }
    public string DailyListDatetime { get; set; }
    public string ExDateText { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public DateOnly CalendarDay { get; set; }
    public DateOnly? ExDate { get; set; }
    public string EventCode { get; set; }
    public string Reason { get; set; }
    public string OldSymbol { get; set; }
    public string NewSymbol { get; set; }
    public string OldMarket { get; set; }
    public string NewMarket { get; set; }
    public string OldClass { get; set; }
    public string NewClass { get; set; }
    public string AddFlag { get; set; }
    public string DeleteFlag { get; set; }
    public string ChangeSymbolFlag { get; set; }
    public string ForwardRate { get; set; }
    public string ReverseRate { get; set; }
    public string OldAdrRate { get; set; }
    public string NewAdrRate { get; set; }

    [Required, Column(TypeName = "jsonb")]
    public string PayloadJson { get; set; }

    [Required, MaxLength(64)]
    public string PayloadDigest { get; set; }

    public Guid? SupersedesEntryId { get; set; }
    public FinraDailyListDisposition Disposition { get; set; }
}
