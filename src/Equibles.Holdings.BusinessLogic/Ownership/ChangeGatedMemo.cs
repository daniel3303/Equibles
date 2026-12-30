using System.Globalization;
using Equibles.Holdings.Data.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// A stock-independent version part reused across reads while the change log digests of its tables
/// stand still. The digests only gate the reuse; the value itself enters the version.
/// </summary>
internal static class ChangeGatedMemo
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The given keys' digests as one gate, or null when the reader handed none, or lacks a key.
    /// </summary>
    public static string Digest(IReadOnlyDictionary<string, long> digests, params string[] keys)
    {
        if (digests == null)
            return null;
        var parts = new List<string>();
        foreach (var key in keys)
        {
            if (!digests.TryGetValue(key, out var digest))
                return null;
            parts.Add(key + "=" + digest.ToString(CultureInfo.InvariantCulture));
        }
        return string.Join("/", parts);
    }

    /// <summary>
    /// The revision of the position triggers the digests were read with, or null when they carry none. A re-enabled
    /// trigger can have missed writes without moving any journal key, so what rests on the digests names it too.
    /// </summary>
    public static string TriggerGeneration(IReadOnlyDictionary<string, long> digests) =>
        TriggerGeneration(digests, HolderListChangeKeys.PositionTriggerGeneration);

    /// <summary>
    /// The revision of the trigger group matching <paramref name="prefix"/> that the digests were
    /// read with, or null when they carry none.
    /// </summary>
    public static string TriggerGeneration(
        IReadOnlyDictionary<string, long> digests,
        string prefix
    ) => digests?.Keys.FirstOrDefault(key => key.StartsWith(prefix, StringComparison.Ordinal));

    public static bool TryGet<T>(IMemoryCache cache, string key, string digest, out T value)
    {
        if (
            cache != null
            && digest != null
            && cache.TryGetValue(key, out Entry<T> entry)
            && entry.Digest == digest
        )
        {
            value = entry.Value;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// The value stored under <paramref name="digest"/>, or a fresh one stored under it. The caller
    /// reads the digests before this runs, so a write committing meanwhile leaves a newer value under
    /// older digests, which no later read matches; without digests nothing is reused. A
    /// <see cref="KeepNothingRead"/> always computes and stores nothing.
    /// </summary>
    public static async Task<T> Get<T>(
        IMemoryCache cache,
        string key,
        string digest,
        Func<Task<T>> compute
    )
    {
        if (cache == null || digest == null || KeepNothingRead.Active)
            return await compute();
        if (TryGet<T>(cache, key, digest, out var cached))
            return cached;
        var value = await compute();
        Set(cache, key, digest, value);
        return value;
    }

    /// <summary>
    /// Stores <paramref name="value"/> under <paramref name="digest"/> for <see cref="TryGet{T}"/>.
    /// </summary>
    public static void Set<T>(IMemoryCache cache, string key, string digest, T value) =>
        cache.Set(key, new Entry<T>(digest, value), Lifetime);

    private sealed record Entry<T>(string Digest, T Value);
}
