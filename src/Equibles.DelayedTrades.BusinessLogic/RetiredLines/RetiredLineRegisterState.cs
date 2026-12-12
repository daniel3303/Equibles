using Equibles.Core.AutoWiring;
using Equibles.Integrations.Esma.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.DelayedTrades.BusinessLogic.RetiredLines;

// The register's terminated lines of each market as last read, and the local day they were read on: the register is
// asked once a local day, so a line the market delists next month arrives on its own. A singleton, because the
// service is resolved anew for every pass; a restart reads the register again.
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
