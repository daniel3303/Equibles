using Equibles.Integrations.Sec.Contracts;

namespace Equibles.Sec.HostedService;

/// <summary>One archive slice's right to run, asked again before each of its requests.</summary>
public sealed class SecArchiveWorkPermit : ISecArchiveRequestGate, IDisposable
{
    private readonly SecArchiveWorkSignal _signal;
    private readonly TimeSpan _longestPause;
    private readonly CancellationTokenSource _ended = new();

    internal SecArchiveWorkPermit(SecArchiveWorkSignal signal, string cik, TimeSpan longestPause)
    {
        _signal = signal;
        _longestPause = longestPause;
        Cik = cik;
    }

    internal string Cik { get; }

    public CancellationToken Ended => _ended.Token;

    public async Task<CancellationToken?> WaitForTurn(CancellationToken cancellationToken)
    {
        using var pause = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _ended.Token
        );
        pause.CancelAfter(_longestPause);
        try
        {
            return await _signal.WaitForTurn(pause.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // CancelAsync runs the slice's continuations on the thread pool, never on the live caller.
    internal void End() => _ = _ended.CancelAsync();

    public void Dispose() => _signal.Leave(this);
}
