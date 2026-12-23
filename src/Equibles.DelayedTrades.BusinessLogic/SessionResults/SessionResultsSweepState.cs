using Equibles.Core.AutoWiring;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.DelayedTrades.BusinessLogic.SessionResults;

// The closed-date sweep's memory between passes, per market: the local day it last ran and the candidate dates it left
// to ask the venue, newest first. A singleton, because the repair service is resolved anew for every pass; a restart
// only runs the day's sweep again.
[Service(ServiceLifetime.Singleton)]
public class SessionResultsSweepState
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateOnly SweptOn, List<DateOnly> Pending)> _markets = new(
        StringComparer.Ordinal
    );

    public bool SweptOn(string marketCode, DateOnly localDay)
    {
        lock (_gate)
            return _markets.TryGetValue(marketCode, out var entry) && entry.SweptOn == localDay;
    }

    public void Record(string marketCode, DateOnly localDay, IEnumerable<DateOnly> pending)
    {
        lock (_gate)
            _markets[marketCode] = (localDay, pending.OrderByDescending(date => date).ToList());
    }

    public IReadOnlyList<DateOnly> Pending(string marketCode)
    {
        lock (_gate)
            return _markets.TryGetValue(marketCode, out var entry) ? entry.Pending.ToList() : [];
    }

    public void Remove(string marketCode, DateOnly date)
    {
        lock (_gate)
            if (_markets.TryGetValue(marketCode, out var entry))
                entry.Pending.Remove(date);
    }
}
