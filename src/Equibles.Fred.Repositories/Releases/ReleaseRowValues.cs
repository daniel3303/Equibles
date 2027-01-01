namespace Equibles.Fred.Repositories.Releases;

/// <summary>What one calendar row can state; <see cref="Readings"/> is empty on a past row.</summary>
public sealed record ReleaseRowValues(
    ReleaseValueStatus Status,
    IReadOnlyList<ReleaseReading> Readings
)
{
    public IReadOnlyList<ReleaseForwardFigure> ForwardFigures { get; init; } = [];

    public ReleaseReading Headline => Readings.FirstOrDefault(reading => reading.IsHeadline);
}
