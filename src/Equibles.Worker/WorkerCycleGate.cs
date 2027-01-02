using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Equibles.Worker;

/// <summary>
/// Process-wide gate that bounds how many heavy background cycles execute simultaneously and
/// paces initial first-cycle launches after a host restart so workers do not stampede shared resources.
/// </summary>
public sealed class WorkerCycleGate : IDisposable
{
    internal static readonly IDisposable NoOpPermit = new NoOpDisposable();

    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _cycleSemaphore;
    private readonly TimeSpan _startupPaceInterval;
    private readonly SemaphoreSlim _startupSemaphore;
    private DateTimeOffset _nextStartupAllowedAt = DateTimeOffset.MinValue;

    public WorkerCycleGate(
        IOptions<WorkerCycleGateOptions> options,
        TimeProvider timeProvider = null
    )
    {
        var resolved = options?.Value ?? new WorkerCycleGateOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (resolved.MaxConcurrentCycles > 0)
        {
            _cycleSemaphore = new SemaphoreSlim(
                resolved.MaxConcurrentCycles,
                resolved.MaxConcurrentCycles
            );
        }

        if (resolved.StartupPaceIntervalMilliseconds > 0)
        {
            _startupPaceInterval = TimeSpan.FromMilliseconds(
                resolved.StartupPaceIntervalMilliseconds
            );
            _startupSemaphore = new SemaphoreSlim(1, 1);
        }
    }

    public static ValueTask<IDisposable> AcquireIfConfigured(
        IServiceProvider services,
        CancellationToken cancellationToken
    ) =>
        services.GetService<WorkerCycleGate>()?.Acquire(cancellationToken)
        ?? ValueTask.FromResult(NoOpPermit);

    public ValueTask<IDisposable> Acquire(CancellationToken cancellationToken)
    {
        if (_cycleSemaphore is null)
        {
            return ValueTask.FromResult(NoOpPermit);
        }

        return AcquireCore(cancellationToken);
    }

    /// <summary>
    /// Attempts to claim a cycle slot without blocking so hybrid lanes can skip optional heavy
    /// work and keep their fast path responsive while the gate is saturated.
    /// </summary>
    public bool TryAcquire(out IDisposable permit)
    {
        if (_cycleSemaphore is null)
        {
            permit = NoOpPermit;
            return true;
        }

        try
        {
            if (_cycleSemaphore.Wait(0))
            {
                permit = new CyclePermit(_cycleSemaphore);
                return true;
            }
        }
        catch (ObjectDisposedException)
        {
            // Host teardown can dispose the singleton gate while a worker checks capacity.
        }

        permit = NoOpPermit;
        return false;
    }

    private async ValueTask<IDisposable> AcquireCore(CancellationToken cancellationToken)
    {
        await _cycleSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new CyclePermit(_cycleSemaphore);
    }

    /// <summary>
    /// Spaces consecutive first-cycle admissions by <see cref="WorkerCycleGateOptions.StartupPaceIntervalMilliseconds"/>
    /// and releases the pacing lock before returning so no worker holds a startup permit while running its cycle.
    /// </summary>
    public Task PaceStartup(CancellationToken cancellationToken) =>
        _startupSemaphore is null ? Task.CompletedTask : PaceStartupCore(cancellationToken);

    private async Task PaceStartupCore(CancellationToken cancellationToken)
    {
        await _startupSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            if (now < _nextStartupAllowedAt)
            {
                await Task.Delay(_nextStartupAllowedAt - now, _timeProvider, cancellationToken)
                    .ConfigureAwait(false);
                now = _timeProvider.GetUtcNow();
            }

            _nextStartupAllowedAt = now + _startupPaceInterval;
        }
        finally
        {
            try
            {
                _startupSemaphore.Release();
            }
            catch (ObjectDisposedException)
            {
                // Host teardown can dispose the singleton gate while startup pacing unwinds.
            }
        }
    }

    public void Dispose()
    {
        _cycleSemaphore?.Dispose();
        _startupSemaphore?.Dispose();
    }

    private sealed class CyclePermit(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim _semaphore = semaphore;

        public void Dispose()
        {
            var semaphore = Interlocked.Exchange(ref _semaphore, null);
            if (semaphore is null)
            {
                return;
            }

            try
            {
                semaphore.Release();
            }
            catch (ObjectDisposedException)
            {
                // Host teardown can dispose the singleton gate while an active cycle unwinds.
            }
        }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
