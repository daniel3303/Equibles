namespace Equibles.Integrations.Fred.Models;

/// <summary>
/// What a conditional read of a series' metadata found. <see cref="Modified"/> is false when FRED
/// answered 304 (no change since the date asked about); otherwise <see cref="LastModified"/> is
/// when FRED last changed the series, or null when FRED stated no such time.
/// </summary>
public record FredSeriesModification(bool Modified, DateTimeOffset? LastModified)
{
    public static readonly FredSeriesModification NotModified = new(false, null);
}
