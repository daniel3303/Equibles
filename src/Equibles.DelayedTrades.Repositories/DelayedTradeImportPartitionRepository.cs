using System.Collections.Concurrent;
using System.Data;
using System.Text;
using Equibles.Data;
using Equibles.DelayedTrades.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.DelayedTrades.Repositories;

public class DelayedTradeImportPartitionRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<DelayedTradeImportPartition>(dbContext)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcessSettleLocks = new(
        StringComparer.Ordinal
    );

    public Task<DelayedTradeImportPartition> GetMarker(
        string dataset,
        DateOnly partitionDate,
        string scopeKey,
        CancellationToken cancellationToken = default
    ) =>
        GetAll()
            .SingleOrDefaultAsync(
                row =>
                    row.Dataset == dataset
                    && row.PartitionDate == partitionDate
                    && row.ScopeKey == scopeKey,
                cancellationToken
            );

    public IQueryable<DelayedTradeImportPartition> GetByScope(string dataset, string scopeKey) =>
        GetAll().Where(row => row.Dataset == dataset && row.ScopeKey == scopeKey);

    // The rows of a family keyed MARKET:ITEM, of every item of the market.
    public IQueryable<DelayedTradeImportPartition> GetByMarketItems(
        string dataset,
        string marketCode
    )
    {
        var prefix = marketCode + ":";
        return GetAll().Where(row => row.Dataset == dataset && row.ScopeKey.StartsWith(prefix));
    }

    public Task<DelayedTradeImportPartition> GetLatestMarker(
        string dataset,
        string scopeKey,
        CancellationToken cancellationToken = default
    ) =>
        GetByScope(dataset, scopeKey)
            .OrderByDescending(row => row.PartitionDate)
            .FirstOrDefaultAsync(cancellationToken);

    // Serializes settling one (market, sessionDate) across overlapping workers and within the process so a
    // fallback settle and an authoritative settle cannot interleave marker checks, bar writes and MarkImported.
    // Must be invoked on a dedicated scope whose DbContext is kept open solely for the advisory lock lifetime.
    public async Task<IAsyncDisposable> AcquireSessionSettleLock(
        string scopeKey,
        DateOnly partitionDate,
        IAsyncDisposable ownerScope,
        CancellationToken cancellationToken = default
    )
    {
        var token = $"delayed-trades-settle:{scopeKey}:{partitionDate:yyyy-MM-dd}";
        var gate = InProcessSettleLocks.GetOrAdd(token, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        if (!DbContext.Database.IsRelational())
            return new SessionSettleLockLease(gate, null, 0, ownerScope);

        var key = StableLockKey(token);
        try
        {
            await DbContext.Database.OpenConnectionAsync(cancellationToken);
            await DbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_lock({key})",
                cancellationToken
            );
            return new SessionSettleLockLease(gate, DbContext, key, ownerScope);
        }
        catch
        {
            await DbContext.Database.CloseConnectionAsync();
            gate.Release();
            throw;
        }
    }

    // 64-bit FNV-1a: stable across processes and architectures for PostgreSQL advisory lock keys.
    internal static long StableLockKey(string value)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            foreach (var b in Encoding.UTF8.GetBytes(value))
            {
                hash ^= b;
                hash *= 1099511628211UL;
            }
            return (long)hash;
        }
    }

    private sealed class SessionSettleLockLease(
        SemaphoreSlim gate,
        EquiblesFinancialDbContext dbContext,
        long lockKey,
        IAsyncDisposable ownerScope
    ) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                if (dbContext != null)
                {
                    try
                    {
                        if (dbContext.Database.GetDbConnection().State == ConnectionState.Open)
                            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT pg_advisory_unlock({lockKey})"
                            );
                    }
                    finally
                    {
                        await dbContext.Database.CloseConnectionAsync();
                    }
                }
            }
            finally
            {
                try
                {
                    if (ownerScope != null)
                        await ownerScope.DisposeAsync();
                }
                finally
                {
                    gate.Release();
                }
            }
        }
    }
}
