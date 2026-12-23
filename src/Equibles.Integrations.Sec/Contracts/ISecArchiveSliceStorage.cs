using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec.Contracts;

/// <summary>The durable side of an archive slice.</summary>
public interface ISecArchiveSliceStorage
{
    /// <summary>
    /// The outcome storage already proves for each canonical accession, looked up before any
    /// download. An absent accession reopens a filing the checkpoint calls held.
    /// </summary>
    Task<IReadOnlyDictionary<string, SecArchiveStoreOutcome>> FindKnown(
        IReadOnlyList<SecArchiveListingEntry> entries,
        CancellationToken cancellationToken
    );

    /// <summary>Stores one complete submission idempotently and returns only after it is durable.</summary>
    ValueTask<SecArchiveStoreOutcome> Store(
        SecArchiveListingEntry entry,
        ReadOnlyMemory<byte> submission,
        CancellationToken cancellationToken
    );

    /// <summary>Called after each listing read and after each stored document or recorded gap.</summary>
    Task SaveCheckpoint(SecArchiveCheckpoint checkpoint, CancellationToken cancellationToken);
}
