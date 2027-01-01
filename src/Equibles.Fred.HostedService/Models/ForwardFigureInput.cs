using Equibles.Fred.Data.Models;

namespace Equibles.Fred.HostedService.Models;

/// <summary>
/// A figure as published. ReadAt is the instant the caller read the document, and AnnouncementDate is the
/// scheduled release date to which the caller matched it. SourceKey and EvidenceFingerprint are internal.
/// </summary>
public sealed record ForwardFigureInput(
    Guid FredReleaseId,
    Guid FredSeriesId,
    DateOnly TargetPeriod,
    string ReleaseStage,
    ForwardFigureKind Kind,
    string SourceKey,
    ForwardFigureMeasure Measure,
    decimal Value,
    string Units,
    bool MatchesSeriesMeasureAndUnits,
    DateOnly PublishedOn,
    DateTimeOffset ReadAt,
    DateOnly AnnouncementDate,
    string EvidenceFingerprint,
    bool Retrospective = false
);
