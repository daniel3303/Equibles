namespace Equibles.Media.BusinessLogic.Storage.Objects;

/// <summary>
/// A bucket of bytes by key. An upload that returns is durable, and no reader ever sees part of
/// one, so the store needs none of the filesystem's flush and rename steps.
/// </summary>
public interface IObjectStore
{
    /// <summary>The stored length of the object, or null when the bucket holds none under the key.</summary>
    Task<long?> Length(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the bucket already holds exactly this content under the key. An object of another
    /// length, or one whose recorded checksum is not the content's, does not count: a bucket
    /// filled from a copy of a disk may carry a file the disk had damaged.
    /// </summary>
    Task<bool> Holds(string key, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>The whole object. Throws <see cref="FileNotFoundException"/> when it is missing.</summary>
    Task<byte[]> Get(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// A seekable read stream over the object, for range requests. Throws
    /// <see cref="FileNotFoundException"/> when it is missing. The caller disposes it.
    /// </summary>
    Task<Stream> OpenRead(string key, CancellationToken cancellationToken = default);

    Task Put(string key, byte[] content, CancellationToken cancellationToken = default);

    /// <summary>Whether the bucket keeps an object's earlier versions, which makes <see cref="Trash"/> reversible.</summary>
    Task<bool> KeepsVersions(CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the object out of reads while the bucket keeps its bytes as an earlier version, so
    /// <see cref="Restore"/> can bring it back until the bucket's own rules expire that version.
    /// Throws when the bucket keeps no versions, where the removal would be final.
    /// </summary>
    Task Trash(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Brings a trashed object back. True when the key reads again (also when it was never
    /// trashed, or was written anew since); false when no version of it is left.
    /// </summary>
    Task<bool> Restore(string key, CancellationToken cancellationToken = default);

    /// <summary>Objects under a prefix in key order, starting after <paramref name="startAfter"/> when given.</summary>
    IAsyncEnumerable<StoredObject> List(
        string prefix,
        string startAfter = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Every key under a prefix in key order, trashed ones included, each with the state of its
    /// newest version.
    /// </summary>
    IAsyncEnumerable<StoredObject> ListWithTrashed(
        string prefix,
        string startAfter = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>One key of the store, as a listing reports it.</summary>
/// <param name="Trashed">The key's newest version is a removal: reads miss it until it is restored.</param>
public readonly record struct StoredObject(
    string Key,
    long Length,
    DateTime LastModifiedUtc,
    bool Trashed = false
);
