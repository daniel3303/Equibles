using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;

namespace Equibles.UnitTests.DelayedTrades;

// A Euronext location whose two files are whatever the test last set; a file not set is down.
internal sealed class ScriptedVenue : IDelayedTradeSource
{
    private readonly EuronextDelayedTradeSource _inner = new(new HttpClient());

    public Func<DelayedTradeFile> Current { get; set; } =
        () => throw new HttpRequestException("the current-session file is down");
    public Func<DelayedTradeFile> Previous { get; set; } =
        () => throw new HttpRequestException("the previous-session file is down");
    public List<DelayedTradeWindow> Fetches { get; } = [];
    public string SourceKey => EuronextDelayedTradeTerms.SourceKey;
    public DelayedTradeAttribution Attribution => EuronextDelayedTradeTerms.Attribution;

    public Task<DelayedTradeFile> Fetch(
        string locationCode,
        DelayedTradeWindow window,
        CancellationToken cancellationToken
    )
    {
        Fetches.Add(window);
        return Task.FromResult(
            window == DelayedTradeWindow.CurrentSession ? Current() : Previous()
        );
    }

    public IEnumerable<DelayedTradePrint> Parse(
        DelayedTradeFile served,
        DelayedTradeParseCounters counters
    ) => _inner.Parse(served, counters);
}
