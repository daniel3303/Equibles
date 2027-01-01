using Equibles.Fred.Data.Models;

namespace Equibles.Fred.Repositories.Releases;

/// <summary>A figure about the release that was on record before its announcement date.</summary>
public sealed record ReleaseForwardFigure(
    string SeriesId,
    ForwardFigureKind Kind,
    ForwardFigureMeasure Measure,
    decimal Value,
    string Units,
    DateOnly TargetPeriod,
    string ReleaseStage,
    DateOnly PublishedOn,
    bool MatchesSeriesMeasureAndUnits
);
