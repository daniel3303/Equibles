using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>A shared size limit for full N-PORT and other source rows kept across requests.</summary>
public sealed class HolderSourceRowsMemo(MemoryCache storage = null) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private readonly MemoryCache _storage =
        storage ?? new MemoryCache(new MemoryCacheOptions { SizeLimit = 24_000 });

    // Kept apart from the rows, as a full row store rejects even a small entry. Bounded by entry
    // count, above the listings a crawl reads in one lifetime: each holds a gate and a version.
    private readonly MemoryCache _versions = new(new MemoryCacheOptions { SizeLimit = 100_000 });

    internal bool TryGet(string key, string gate, out Result result)
    {
        if (
            gate != null
            && !KeepNothingRead.Active
            && _storage.TryGetValue(key, out Entry entry)
            && entry.Gate == gate
        )
        {
            result = entry.Value;
            return true;
        }

        result = null;
        return false;
    }

    internal static Task<Result> Read(
        HolderSourceRowsMemo memo,
        string key,
        string gate,
        Func<Task<IReadOnlyList<StockHolderRow>>> read
    ) => Read(memo, key, gate, read, keepVersion: false);

    /// <summary>
    /// As <c>Read</c>, but a later read under the same gate gets the version even after the row
    /// limit rejected or evicted the rows, with null <see cref="Result.Rows"/>: the gate fixes the
    /// rows, so the version stays exact for it.
    /// </summary>
    internal static Task<Result> ReadVersion(
        HolderSourceRowsMemo memo,
        string key,
        string gate,
        Func<Task<IReadOnlyList<StockHolderRow>>> read
    ) => Read(memo, key, gate, read, keepVersion: true);

    private static async Task<Result> Read(
        HolderSourceRowsMemo memo,
        string key,
        string gate,
        Func<Task<IReadOnlyList<StockHolderRow>>> read,
        bool keepVersion
    )
    {
        // A read that keeps nothing reads its source as if no memo were registered.
        if (KeepNothingRead.Active)
            memo = null;
        if (memo != null && memo.TryGet(key, gate, out var cached))
            return cached;
        if (
            keepVersion
            && memo != null
            && gate != null
            && memo._versions.TryGetValue(key, out Entry kept)
            && kept.Gate == gate
        )
            return kept.Value;

        var rows = await read();
        var result = new Result(rows, VersionHash.OfRows(rows));
        if (memo != null && gate != null)
        {
            // Charge empty results and keys too. Compaction or a rejected over-capacity entry just
            // makes the next request read the source within its snapshot.
            memo._storage.Set(
                key,
                new Entry(gate, result),
                new MemoryCacheEntryOptions
                {
                    Size = Math.Max(8, rows.Count),
                    AbsoluteExpirationRelativeToNow = Lifetime,
                }
            );
            if (keepVersion)
                memo._versions.Set(
                    key,
                    new Entry(gate, result with { Rows = null }),
                    new MemoryCacheEntryOptions
                    {
                        Size = 1,
                        AbsoluteExpirationRelativeToNow = Lifetime,
                    }
                );
        }

        return result;
    }

    public void Dispose()
    {
        _storage.Dispose();
        _versions.Dispose();
    }

    internal sealed record Result(IReadOnlyList<StockHolderRow> Rows, string Version);

    private sealed record Entry(string Gate, Result Value);
}
