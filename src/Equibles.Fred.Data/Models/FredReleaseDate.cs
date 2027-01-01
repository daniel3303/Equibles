using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.Data.Models;

// A scheduled or realized publication date of a release. A US release's upcoming dates come from its
// agency's own schedule, then FRED's release calendar (include_release_dates_with_no_data=true), then
// the budget office's yearly schedule; other countries' from their publishers.
[Index(nameof(FredReleaseId), nameof(Date), IsUnique = true)]
[Index(nameof(Date))]
public class FredReleaseDate
{
    public const string AdvanceStage = "advance";

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid FredReleaseId { get; set; }
    public virtual FredRelease FredRelease { get; set; }

    public DateOnly Date { get; set; }

    // The period the release covers, as the publisher states it; FRED's calendar states none.
    [MaxLength(64)]
    public string ReferencePeriod { get; set; }

    // Estimate stage as the publisher states it, when the date and reference period are known.
    [MaxLength(32)]
    public string ReleaseStage { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
