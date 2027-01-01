namespace Equibles.Fred.Repositories.Releases;

/// <summary>
/// One series of a calendar row. <paramref name="Actual"/> is null until the value the release published is stored, and
/// <paramref name="Previous"/> is then the newest value known before it.
/// </summary>
public sealed record ReleaseReading(
    string SeriesId,
    string Title,
    string Units,
    bool IsHeadline,
    DateOnly? ActualDate,
    decimal? Actual,
    DateOnly? PreviousDate,
    decimal? Previous
)
{
    public decimal? Change => Actual - Previous;
}
