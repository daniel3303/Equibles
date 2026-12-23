using Equibles.CommonStocks.Data.Helpers;
using Equibles.Sec.HostedService.Contracts;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Closed from process start until the first discovery and its fresh passes succeed, and again from
/// each later discovery until its own do. A cycle that fails before that leaves it closed.
/// </summary>
public sealed class SecArchiveWorkSignal : ISecArchiveWorkSignal
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _claims = new(StringComparer.Ordinal);
    private readonly HashSet<SecArchiveWorkPermit> _permits = [];
    private bool _discovered;
    private volatile bool _isInitialized;
    private int _freshWork;
    private TaskCompletionSource _available = NewWait();
    private CancellationTokenSource _turn;

    public void BeginDiscovery() => Change(() => _discovered = false);

    public void CompleteInitialFreshPass()
    {
        _isInitialized = true;
        Change(() => _discovered = true);
    }

    public bool IsInitialized => _isInitialized;

    public IDisposable EnterFreshWork()
    {
        Change(() => _freshWork++);
        return new Scope(() => Change(() => _freshWork--));
    }

    public IDisposable ClaimIssuer(IEnumerable<string> ciks)
    {
        var claimed = ciks.Select(CikNormalizer.Canonicalize)
            .Where(cik => !string.IsNullOrEmpty(cik))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        SecArchiveWorkPermit[] ended;
        lock (_lock)
        {
            foreach (var cik in claimed)
                _claims[cik] = _claims.GetValueOrDefault(cik) + 1;
            ended = _permits.Where(permit => claimed.Contains(permit.Cik)).ToArray();
        }
        foreach (var permit in ended)
            permit.End();
        return new Scope(() =>
        {
            lock (_lock)
            {
                foreach (var cik in claimed)
                    _claims[cik]--;
                foreach (var cik in claimed.Where(cik => _claims[cik] == 0))
                    _claims.Remove(cik);
            }
        });
    }

    public Task WaitUntilAvailableAsync(CancellationToken cancellationToken) =>
        WaitForTurn(cancellationToken);

    public SecArchiveWorkPermit TryEnterArchive(string cik, TimeSpan longestPause)
    {
        var permit = new SecArchiveWorkPermit(this, CikNormalizer.Canonicalize(cik), longestPause);
        lock (_lock)
        {
            if (_claims.ContainsKey(permit.Cik))
                return null;
            _permits.Add(permit);
            return permit;
        }
    }

    internal async Task<CancellationToken> WaitForTurn(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task available;
            lock (_lock)
            {
                if (_turn != null)
                    return _turn.Token;
                available = _available.Task;
            }
            await available.WaitAsync(cancellationToken);
        }
    }

    internal void Leave(SecArchiveWorkPermit permit)
    {
        lock (_lock)
            _permits.Remove(permit);
    }

    private void Change(Action change)
    {
        CancellationTokenSource ended = null;
        lock (_lock)
        {
            change();
            var available = _discovered && _freshWork == 0;
            if (available && _turn == null)
            {
                _turn = new();
                _available.SetResult();
            }
            else if (!available && _turn != null)
            {
                ended = _turn;
                _turn = null;
                _available = NewWait();
            }
        }
        // CancelAsync runs archive continuations on the thread pool, never on the live caller.
        if (ended != null)
            _ = ended.CancelAsync();
    }

    private static TaskCompletionSource NewWait() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Scope(Action leave) : IDisposable
    {
        private Action _leave = leave;

        public void Dispose() => Interlocked.Exchange(ref _leave, null)?.Invoke();
    }
}
