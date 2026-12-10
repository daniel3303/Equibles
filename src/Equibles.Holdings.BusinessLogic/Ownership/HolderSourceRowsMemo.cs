using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>A shared size limit for full N-PORT and other source rows kept across requests.</summary>
public sealed class HolderSourceRowsMemo(MemoryCache storage = null) : IDisposable
{
    private readonly MemoryCache _storage =
        storage ?? new MemoryCache(new MemoryCacheOptions { SizeLimit = 24_000 });

    internal bool TryGet(string key, string gate, out Result result)
    {
        if (gate != null && _storage.TryGetValue(key, out Entry entry) && entry.Gate == gate)
        {
            result = entry.Value;
            return true;
        }

        result = null;
        return false;
    }

    internal static async Task<Result> Read(
        HolderSourceRowsMemo memo,
        string key,
        string gate,
        Func<Task<IReadOnlyList<StockHolderRow>>> read
    )
    {
        if (memo != null && memo.TryGet(key, gate, out var cached))
            return cached;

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
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30),
                }
            );
        }

        return result;
    }

    public void Dispose() => _storage.Dispose();

    internal sealed record Result(IReadOnlyList<StockHolderRow> Rows, string Version);

    private sealed record Entry(string Gate, Result Value);
}
