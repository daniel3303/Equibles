using Microsoft.EntityFrameworkCore;

namespace Equibles.Fred.Data.Models;

[Index(nameof(FredSeriesId), nameof(Date), IsUnique = true)]
[Index(nameof(Date))]
public class FredObservation
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid FredSeriesId { get; set; }
    public virtual FredSeries FredSeries { get; set; }

    public DateOnly Date { get; set; }

    public decimal? Value { get; set; }

    // When the period's value was first stored: a revision overwrites Value and keeps this, which is how the release
    // calendar tells a new print from an older one.
    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
