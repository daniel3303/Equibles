using System.Collections.Frozen;
using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.FinancialFacts.Repositories;

/// <summary>
/// Process-wide in-memory snapshot of all standard-taxonomy (<c>!= Custom</c>)
/// <see cref="FinancialConcept"/> rows. Refreshes on a 60-second cadence via a
/// single-flight background load in an isolated DI scope while serving the prior
/// immutable snapshot without blocking concurrent readers.
/// </summary>
public sealed class FinancialConceptCatalog : IDisposable
{
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan MaxBackgroundRetryBackoff = TimeSpan.FromSeconds(5);

    internal static readonly FactTaxonomy[] StandardTaxonomies =
    [
        FactTaxonomy.UsGaap,
        FactTaxonomy.Dei,
        FactTaxonomy.IfrsFull,
        FactTaxonomy.Srt,
        FactTaxonomy.Invest,
    ];

    private readonly Func<CancellationToken, Task<IReadOnlyList<ConceptKey>>> _loader;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _refreshInterval;
    private readonly TimeSpan _backgroundRetryBackoff;
    private readonly ILogger<FinancialConceptCatalog> _logger;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _shutdownToken;

    private volatile Snapshot _snapshot;
    private Task<Snapshot> _inFlightLoad;
    private long _generation;
    private long _loadSequence;
    private long _inFlightLoadId;
    private DateTimeOffset? _retryBackgroundAfterUtc;
    private bool _disposed;

    [ActivatorUtilitiesConstructor]
    public FinancialConceptCatalog(
        IServiceScopeFactory scopeFactory,
        TimeProvider clock = null,
        ILogger<FinancialConceptCatalog> logger = null,
        TimeSpan? refreshInterval = null
    )
        : this(CreateScopeLoader(scopeFactory), clock, refreshInterval, logger) { }

    internal FinancialConceptCatalog(
        Func<CancellationToken, Task<IReadOnlyList<ConceptKey>>> loader,
        TimeProvider clock = null,
        TimeSpan? refreshInterval = null,
        ILogger<FinancialConceptCatalog> logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(loader);
        var interval = refreshInterval ?? DefaultRefreshInterval;
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(refreshInterval),
                interval,
                "Refresh interval must be positive."
            );

        _loader = loader;
        _clock = clock ?? TimeProvider.System;
        _refreshInterval = interval;
        _backgroundRetryBackoff =
            interval < MaxBackgroundRetryBackoff ? interval : MaxBackgroundRetryBackoff;
        _logger = logger;
        _shutdownToken = _disposeCts.Token;
    }

    /// <summary>
    /// Returns the current immutable standard-taxonomy snapshot, or <see langword="null"/> if
    /// the catalog is cold and the initial load failed (or the catalog has been disposed), in
    /// which case the caller falls through to the database.
    /// </summary>
    public ValueTask<
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), ConceptKey>
    > GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var snapshot = _snapshot;
        if (snapshot != null)
        {
            var now = _clock.GetUtcNow();
            if (now - snapshot.LoadedAtUtc < _refreshInterval)
                return ValueTask.FromResult(snapshot.Entries);

            return ValueTask.FromResult(ServeStaleAndTriggerRefresh(snapshot, now));
        }

        return AwaitColdLoadAsync(cancellationToken);
    }

    /// <summary>
    /// Drops the cached snapshot so the next read reloads fresh from the database.
    /// </summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _generation++;
            _snapshot = null;
            _inFlightLoad = null;
            _inFlightLoadId = 0;
            _retryBackgroundAfterUtc = null;
        }
    }

    internal Task WaitForInFlightRefreshAsync()
    {
        lock (_gate)
        {
            return _inFlightLoad ?? Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        Task<Snapshot> inFlight;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            inFlight = _inFlightLoad;
            _inFlightLoad = null;
            _inFlightLoadId = 0;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        if (inFlight == null || inFlight.IsCompleted)
        {
            _disposeCts.Dispose();
        }
        else
        {
            _ = inFlight.ContinueWith(
                static (_, state) => ((CancellationTokenSource)state).Dispose(),
                _disposeCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }
    }

    private IReadOnlyDictionary<
        (FactTaxonomy Taxonomy, string Tag),
        ConceptKey
    > ServeStaleAndTriggerRefresh(Snapshot staleSnapshot, DateTimeOffset now)
    {
        lock (_gate)
        {
            var current = _snapshot;
            if (current != null && now - current.LoadedAtUtc < _refreshInterval)
                return current.Entries;

            if (
                !_disposed
                && _inFlightLoad == null
                && (_retryBackgroundAfterUtc == null || now >= _retryBackgroundAfterUtc.Value)
            )
            {
                StartLoadLocked(_generation);
            }

            return (current ?? staleSnapshot).Entries;
        }
    }

    private async ValueTask<
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), ConceptKey>
    > AwaitColdLoadAsync(CancellationToken cancellationToken)
    {
        Task<Snapshot> loadTask;
        lock (_gate)
        {
            var current = _snapshot;
            if (current != null)
                return current.Entries;
            if (_disposed)
                return null;

            loadTask = _inFlightLoad ?? StartLoadLocked(_generation);
        }

        var loaded = await loadTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        return loaded?.Entries;
    }

    private Task<Snapshot> StartLoadLocked(long generation)
    {
        var loadId = ++_loadSequence;
        _inFlightLoadId = loadId;

        // Suppress ExecutionContext flow before queueing to the thread pool so ambient
        // AsyncLocal state (such as batch query-reuse interceptors) cannot capture or
        // replay the catalog's refresh query.
        var shouldSuppress = !ExecutionContext.IsFlowSuppressed();
        var flow = shouldSuppress ? ExecutionContext.SuppressFlow() : default;
        try
        {
            _inFlightLoad = Task.Run(() => LoadSnapshotAsync(generation, loadId, _shutdownToken));
        }
        finally
        {
            if (shouldSuppress)
                flow.Undo();
        }

        return _inFlightLoad;
    }

    private async Task<Snapshot> LoadSnapshotAsync(
        long startedGeneration,
        long loadId,
        CancellationToken cancellationToken
    )
    {
        var startedAt = _clock.GetUtcNow();
        try
        {
            var keys = await _loader(cancellationToken).ConfigureAwait(false);
            var loaded = BuildSnapshot(keys, startedAt, startedGeneration);

            lock (_gate)
            {
                if (!_disposed && _generation == startedGeneration)
                {
                    _snapshot = loaded;
                    _retryBackgroundAfterUtc = null;
                }

                if (_inFlightLoadId == loadId)
                    _inFlightLoad = null;
            }

            return loaded;
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(
                    ex,
                    "Failed to load standard financial concept catalog; falling back to prior state."
                );
            }

            lock (_gate)
            {
                // Back off only when a prior snapshot can keep serving readers; cold-start
                // failures stay uncached so the next caller retries cleanly.
                if (!_disposed && _generation == startedGeneration && _snapshot != null)
                    _retryBackgroundAfterUtc = _clock.GetUtcNow() + _backgroundRetryBackoff;

                if (_inFlightLoadId == loadId)
                    _inFlightLoad = null;
            }

            return null;
        }
    }

    private static Snapshot BuildSnapshot(
        IReadOnlyList<ConceptKey> keys,
        DateTimeOffset loadedAtUtc,
        long generation
    )
    {
        var entries = new Dictionary<(FactTaxonomy Taxonomy, string Tag), ConceptKey>(keys.Count);
        foreach (var key in keys)
        {
            if (key.Taxonomy != FactTaxonomy.Custom)
                entries[(key.Taxonomy, key.Tag)] = key;
        }

        return new Snapshot(entries.ToFrozenDictionary(), loadedAtUtc, generation);
    }

    private static Func<CancellationToken, Task<IReadOnlyList<ConceptKey>>> CreateScopeLoader(
        IServiceScopeFactory scopeFactory
    )
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        return async cancellationToken =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
            var taxonomies = StandardTaxonomies;
            return await dbContext
                .Set<FinancialConcept>()
                .AsNoTracking()
                .Where(c => taxonomies.Contains(c.Taxonomy))
                .Select(c => new ConceptKey(c.Id, c.Taxonomy, c.Tag))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        };
    }

    private sealed class Snapshot(
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), ConceptKey> entries,
        DateTimeOffset loadedAtUtc,
        long generation
    )
    {
        public IReadOnlyDictionary<
            (FactTaxonomy Taxonomy, string Tag),
            ConceptKey
        > Entries { get; } = entries;

        public DateTimeOffset LoadedAtUtc { get; } = loadedAtUtc;

        public long Generation { get; } = generation;
    }
}
