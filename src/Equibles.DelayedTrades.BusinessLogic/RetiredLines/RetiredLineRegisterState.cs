using Equibles.Core.AutoWiring;
using Equibles.Integrations.Esma.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.DelayedTrades.BusinessLogic.RetiredLines;

// The register's terminated lines of each market as last read, and the local day they were read on: the register is
// asked once a local day, so a line the market delists next month arrives on its own. Beside them, the lines whose
// pages could not be read that day: each waits for the market's next local day, so a line the venue keeps failing
// never holds back the lines due after it. A singleton, because the service is resolved anew for every pass; a
// restart reads the register again and forgets the waits.
[Service(ServiceLifetime.Singleton)]
public class RetiredLineRegisterState
{
    private readonly Lock _gate = new();
    private readonly Dictionary<
        string,
        (DateOnly ReadOn, IReadOnlyList<TerminatedLineRecord> Records)
    > _markets = new(StringComparer.Ordinal);

    public IReadOnlyList<TerminatedLineRecord> ReadOn(string marketCode, DateOnly localDay)
    {
        lock (_gate)
            return _markets.TryGetValue(marketCode, out var entry) && entry.ReadOn == localDay
                ? entry.Records
                : null;
    }

    private readonly Dictionary<string, (DateOnly Day, HashSet<string> Isins)> _waiting = new(
        StringComparer.Ordinal
    );

    public void Wait(string marketCode, DateOnly localDay, string isin)
    {
        lock (_gate)
        {
            if (!_waiting.TryGetValue(marketCode, out var entry) || entry.Day != localDay)
                _waiting[marketCode] = entry = (
                    localDay,
                    new HashSet<string>(StringComparer.Ordinal)
                );
            entry.Isins.Add(isin);
        }
    }

    public IReadOnlySet<string> Waiting(string marketCode, DateOnly localDay)
    {
        lock (_gate)
            return _waiting.TryGetValue(marketCode, out var entry) && entry.Day == localDay
                ? new HashSet<string>(entry.Isins, StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
    }

    public void Record(
        string marketCode,
        DateOnly localDay,
        IReadOnlyList<TerminatedLineRecord> records
    )
    {
        lock (_gate)
            _markets[marketCode] = (localDay, records);
    }
}
