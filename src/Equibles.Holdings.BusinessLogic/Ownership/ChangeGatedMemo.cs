using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// A stock-independent version part reused across reads while the change log digest of its tables
/// stands still. The digest only gates the reuse; the value itself enters the version.
/// </summary>
internal static class ChangeGatedMemo
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The value stored under <paramref name="digest"/>, or a fresh one stored under it. The caller
    /// reads the digest before this runs, so a write committing meanwhile leaves a newer value under
    /// an older digest, which no later read matches; without a digest nothing is reused.
    /// </summary>
    public static async Task<T> Get<T>(
        IMemoryCache cache,
        string key,
        long? digest,
        Func<Task<T>> compute
    )
    {
        if (cache == null || digest == null)
            return await compute();
        if (cache.TryGetValue(key, out Entry<T> entry) && entry.Digest == digest)
            return entry.Value;
        var value = await compute();
        cache.Set(key, new Entry<T>(digest.Value, value), Lifetime);
        return value;
    }

    private sealed record Entry<T>(long Digest, T Value);
}
