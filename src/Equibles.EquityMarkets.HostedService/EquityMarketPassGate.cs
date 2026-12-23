using System.Collections.Concurrent;

namespace Equibles.EquityMarkets.HostedService;

// Lets one pass at a time write a market's directory, so a pass that stands in for a market's list never decides from a
// state the list's own pass is replacing.
public sealed class EquityMarketPassGate
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _markets = new(
        StringComparer.Ordinal
    );

    public async Task<IDisposable> Enter(string marketCode, CancellationToken cancellationToken)
    {
        var market = Market(marketCode);
        await market.WaitAsync(cancellationToken);
        return new Lease(market);
    }

    // Null while another pass holds the market.
    public IDisposable TryEnter(string marketCode)
    {
        var market = Market(marketCode);
        return market.Wait(0) ? new Lease(market) : null;
    }

    private SemaphoreSlim Market(string marketCode) =>
        _markets.GetOrAdd(marketCode, _ => new SemaphoreSlim(1, 1));

    private sealed class Lease(SemaphoreSlim market) : IDisposable
    {
        private SemaphoreSlim _market = market;

        public void Dispose() => Interlocked.Exchange(ref _market, null)?.Release();
    }
}
