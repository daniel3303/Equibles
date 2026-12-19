using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec.Contracts;

/// <summary>Opt-in enumeration of complete SEC submission text on the scoped SEC client.</summary>
public interface ISecEdgarArchiveEnumerator
{
    /// <summary>
    /// Pass the same selection when resuming. Return true from the callback only after
    /// durable storage succeeds. The callback should store idempotently by accession.
    /// The budget and checkpoint remain available if a call fails or is canceled.
    /// Unknown-length bodies that use the last byte defer until there is room to verify EOF.
    /// Completion also requires budget available to request one uncached listing.
    /// </summary>
    Task<SecArchiveRunResult> EnumerateArchive(
        SecArchiveSelection selection,
        SecArchiveBudget budget,
        SecArchiveResumeState state,
        Func<
            SecArchiveListingEntry,
            ReadOnlyMemory<byte>,
            CancellationToken,
            ValueTask<bool>
        > acknowledgeStorage,
        CancellationToken cancellationToken = default
    );
}
