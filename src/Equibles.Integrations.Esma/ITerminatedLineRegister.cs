using Equibles.Integrations.Esma.Models;

namespace Equibles.Integrations.Esma;

// The register's terminated share lines of a set of venues: a line a venue stopped trading, never a suspension.
public interface ITerminatedLineRegister
{
    string Authority { get; }

    // Every ordinary or preference share line (CFI ES or EP) recorded as terminated on one of the venues on or after
    // the date; throws when the register cannot be read whole.
    Task<IReadOnlyList<TerminatedLineRecord>> ListTerminatedShares(
        IReadOnlyCollection<string> venueCodes,
        DateOnly terminatedSince,
        CancellationToken cancellationToken
    );
}
