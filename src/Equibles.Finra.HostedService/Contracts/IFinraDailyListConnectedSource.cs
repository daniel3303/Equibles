using Equibles.Finra.HostedService.Models;

namespace Equibles.Finra.HostedService.Contracts;

public interface IFinraDailyListConnectedSource
{
    /// <summary>
    /// Fetches both symbol columns as one source-atomic union, including the complete
    /// chronology needed for the requested interval. Return null if that contract
    /// cannot be attested. Separate-side discovery responses cannot implement it.
    /// </summary>
    Task<FinraDailyListConnectedCapture> Read(
        IReadOnlyList<string> aliases,
        DateOnly requiredFrom,
        DateOnly requiredThrough,
        int limit,
        CancellationToken cancellationToken
    );
}
