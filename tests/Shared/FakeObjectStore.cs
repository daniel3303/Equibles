using System.Runtime.CompilerServices;
using Equibles.Media.BusinessLogic.Storage.Objects;

namespace Equibles.TestSupport;

/// <summary>
/// A bucket in memory that keeps versions the way a versioned S3 bucket does: a trashed key
/// carries a removal on top of its bytes, and lifting the removal brings the bytes back.
/// </summary>
internal sealed class FakeObjectStore : IObjectStore
{
    private sealed record Version(byte[] Bytes, DateTime ModifiedUtc)
    {
        public bool IsRemoval => Bytes == null;
    }

    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, List<Version>> _keys = new(StringComparer.Ordinal);

    public bool Versioned { get; set; } = true;

    /// <summary>Runs before each upload is stored; throw from it to fail the upload.</summary>
    public Func<string, Task> BeforePut { get; set; }

    public List<string> Puts { get; } = [];
    public List<string> Listings { get; } = [];

    public Task<long?> Length(string key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(Live(key)?.Bytes.LongLength);
        }
    }

    public Task<bool> Holds(
        string key,
        byte[] content,
        CancellationToken cancellationToken = default
    )
    {
        lock (_gate)
        {
            return Task.FromResult(Live(key)?.Bytes.AsSpan().SequenceEqual(content) == true);
        }
    }

    public Task<byte[]> Get(string key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(
                (Live(key) ?? throw new FileNotFoundException("No object.", key)).Bytes
            );
        }
    }

    public async Task<Stream> OpenRead(string key, CancellationToken cancellationToken = default) =>
        new MemoryStream(await Get(key, cancellationToken), writable: false);

    public async Task Put(string key, byte[] content, CancellationToken cancellationToken = default)
    {
        if (BeforePut != null)
        {
            await BeforePut(key);
        }

        lock (_gate)
        {
            Puts.Add(key);
            Versions(key).Add(new Version(content, DateTime.UtcNow));
        }
    }

    public Task<bool> KeepsVersions(CancellationToken cancellationToken = default) =>
        Task.FromResult(Versioned);

    public Task Trash(string key, CancellationToken cancellationToken = default)
    {
        if (!Versioned)
        {
            throw new InvalidOperationException("The bucket keeps no versions.");
        }

        lock (_gate)
        {
            Versions(key).Add(new Version(null, DateTime.UtcNow));
        }

        return Task.CompletedTask;
    }

    public Task<bool> Restore(string key, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_keys.TryGetValue(key, out var versions))
            {
                return Task.FromResult(false);
            }

            while (versions.Count > 0 && versions[^1].IsRemoval)
            {
                versions.RemoveAt(versions.Count - 1);
            }

            if (versions.Count == 0)
            {
                _keys.Remove(key);
            }

            return Task.FromResult(versions.Count > 0);
        }
    }

    public async IAsyncEnumerable<StoredObject> List(
        string prefix,
        string startAfter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        await foreach (var entry in ListWithTrashed(prefix, startAfter, cancellationToken))
        {
            if (!entry.Trashed)
            {
                yield return entry;
            }
        }
    }

    public async IAsyncEnumerable<StoredObject> ListWithTrashed(
        string prefix,
        string startAfter = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        List<StoredObject> entries;
        lock (_gate)
        {
            Listings.Add(startAfter);
            entries =
            [
                .. _keys
                    .Where(k =>
                        k.Key.StartsWith(prefix ?? string.Empty, StringComparison.Ordinal)
                        && (startAfter == null || string.CompareOrdinal(k.Key, startAfter) > 0)
                    )
                    .Select(k => new StoredObject(
                        k.Key,
                        k.Value[^1].Bytes?.LongLength ?? 0,
                        k.Value[^1].ModifiedUtc,
                        k.Value[^1].IsRemoval
                    )),
            ];
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return entry;
        }
    }

    /// <summary>Stores an object as if it had been uploaded at the given time.</summary>
    public void Seed(string key, byte[] content, DateTime modifiedUtc)
    {
        lock (_gate)
        {
            Versions(key).Add(new Version(content, modifiedUtc));
        }
    }

    public bool IsLive(string key)
    {
        lock (_gate)
        {
            return Live(key) != null;
        }
    }

    public bool IsTrashed(string key)
    {
        lock (_gate)
        {
            return _keys.TryGetValue(key, out var versions) && versions[^1].IsRemoval;
        }
    }

    private Version Live(string key) =>
        _keys.TryGetValue(key, out var versions) && !versions[^1].IsRemoval ? versions[^1] : null;

    private List<Version> Versions(string key)
    {
        if (!_keys.TryGetValue(key, out var versions))
        {
            _keys[key] = versions = [];
        }

        return versions;
    }
}
