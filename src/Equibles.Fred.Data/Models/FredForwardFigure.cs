using System.ComponentModel.DataAnnotations;

namespace Equibles.Fred.Data.Models;

public class FredForwardFigure
{
    public const string IdentityIndex = "IX_FredForwardFigure_Identity";

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid FredReleaseId { get; set; }
    public virtual FredRelease FredRelease { get; set; }

    public Guid FredSeriesId { get; set; }
    public virtual FredSeries FredSeries { get; set; }

    public DateOnly TargetPeriod { get; set; }

    [MaxLength(32)]
    public string ReleaseStage { get; set; }

    public ForwardFigureKind Kind { get; set; }

    [Required, MaxLength(64)]
    public string SourceKey { get; set; }

    public ForwardFigureMeasure Measure { get; set; }

    public decimal Value { get; set; }

    [Required, MaxLength(128)]
    public string Units { get; set; }

    public bool MatchesSeriesMeasureAndUnits { get; set; }

    public DateOnly PublishedOn { get; set; }

    public DateTimeOffset ReadAt { get; set; }

    // Schedule refreshes replace date rows, so this is a snapshot rather than a foreign key.
    public DateOnly AnnouncementDate { get; set; }

    public bool Retrospective { get; set; }

    [Required, MaxLength(128)]
    public string EvidenceFingerprint { get; set; }
}
