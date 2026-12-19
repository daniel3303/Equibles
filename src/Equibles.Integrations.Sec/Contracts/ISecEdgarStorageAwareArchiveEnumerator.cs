using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec.Contracts;

/// <summary>Archive enumeration with committed storage checked before submission downloads.</summary>
public interface ISecEdgarStorageAwareArchiveEnumerator : ISecEdgarArchiveEnumerator
{
    /// <summary>
    /// Looks up canonical accessions in bounded batches, including rows marked held in a checkpoint.
    /// An absent accession reopens a stored or already-held resolution.
    /// </summary>
    Task<SecArchiveRunResult> EnumerateArchive(
        SecArchiveSelection selection,
        SecArchiveBudget budget,
        SecArchiveResumeState state,
        Func<
            IReadOnlyList<SecArchiveListingEntry>,
            CancellationToken,
            Task<IReadOnlySet<string>>
        > findStored,
        Func<
            SecArchiveListingEntry,
            ReadOnlyMemory<byte>,
            CancellationToken,
            ValueTask<bool>
        > acknowledgeStorage,
        CancellationToken cancellationToken = default
    );
}
