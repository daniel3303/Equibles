using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.HostedService.Models;

/// <summary>
/// One slice of a host's archive work: whose it is, what it selects, and what it may spend.
/// <paramref name="SelectionKey"/> names one CIK over one fixed window for good; a changed
/// selection needs a key of its own.
/// </summary>
public sealed record SecArchiveSliceRequest(
    string CallerScope,
    string SelectionKey,
    SecArchiveSelection Selection
)
{
    /// <summary>The slice's budgets and retry policy. Its gate is replaced by the work signal's.</summary>
    public SecArchiveSliceOptions Options { get; init; } = new();

    /// <summary>Renewed by every saved checkpoint, so it need only outlast one document.</summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long the slice waits for live work, before it claims the selection and again in place,
    /// before it stops and frees its claim.
    /// </summary>
    public TimeSpan LongestPause { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>When a complete selection is looked at again while its text is being chunked.</summary>
    public TimeSpan ChunkCheckDelay { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Pending notifications the slice may try again; the next slice goes on after them.</summary>
    public int MaxNotifications { get; init; } = 100;

    /// <summary>
    /// Reads the listing again whatever the schedule says, and gives every recorded gap another
    /// attempt. Set it for one slice; the ones after it continue from there.
    /// </summary>
    public bool Reopen { get; init; }
}
