using Equibles.Integrations.Sec.Contracts;

namespace Equibles.Integrations.Sec.Models;

/// <summary>What one slice of archive work may spend before it returns, and what it yields to.</summary>
public sealed record SecArchiveSliceOptions
{
    /// <summary>Complete-submission requests a slice may start, failures included.</summary>
    public int MaxDocuments { get; init; } = 1;

    /// <summary>
    /// Decoded document bytes a slice may read. One document must fit under it with a byte to
    /// spare for proving its end, so no document can need more than a whole slice.
    /// </summary>
    public int MaxDecodedBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>
    /// Submissions index and archive page requests, retries included, counted apart from documents.
    /// At least one per CIK.
    /// </summary>
    public int MaxListingRequests { get; init; } = 16;

    /// <summary>
    /// How long an unfinished verification read stays usable. An older one starts again, so a
    /// verified listing is never older than this when it is recorded.
    /// </summary>
    public TimeSpan LongestVerification { get; init; } = TimeSpan.FromDays(7);

    public SecArchiveRetryPolicy Retry { get; init; } = new();

    /// <summary>Live work the slice steps aside for; null when nothing competes with it.</summary>
    public ISecArchiveRequestGate Gate { get; init; }

    internal SecArchiveBudget CreateBudget()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxDocuments);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDecodedBytes, 2);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxListingRequests);
        return new(MaxDocuments, MaxDecodedBytes, MaxDecodedBytes - 1);
    }
}
