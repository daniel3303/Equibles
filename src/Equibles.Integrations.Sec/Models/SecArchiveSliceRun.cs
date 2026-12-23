namespace Equibles.Integrations.Sec.Models;

/// <summary>How a slice ended and what it spent.</summary>
public sealed record SecArchiveSliceRun(
    SecArchiveRunResult Result,
    int DocumentAttempts,
    long DecodedBytes,
    int ListingRequests
)
{
    /// <summary>
    /// How long to wait at least before the next slice, when this one ran out of listing requests
    /// on a failed answer; null otherwise.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }
}
