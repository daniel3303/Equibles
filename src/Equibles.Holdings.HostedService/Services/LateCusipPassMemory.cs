using Equibles.Core.AutoWiring;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// When this process last judged every watched number (<see cref="LateCusipQuarterService"/>), how far
/// the archives were read then and what the numbers and their splits were. It is lost with the process,
/// so the first pass after a start is a full one.
/// </summary>
[Service(ServiceLifetime.Singleton)]
public class LateCusipPassMemory
{
    // The filings, the fails archive and the calendar can change without any of the rest.
    private static readonly TimeSpan LongestRest = TimeSpan.FromHours(24);

    private (DateTimeOffset At, int Reads, DateOnly? ReadThrough, string Evidence)? _last;

    /// <param name="reads">How many reads are stored.</param>
    /// <param name="readThrough">The greatest day of any of them.</param>
    /// <param name="evidence">A digest of the watched numbers and of their issuers' splits.</param>
    public bool IsDue(DateTimeOffset now, int reads, DateOnly? readThrough, string evidence) =>
        _last is not { } last
        || (last.Reads, last.ReadThrough, last.Evidence) != (reads, readThrough, evidence)
        || now - last.At >= LongestRest;

    /// <summary>Records a pass that covered every number.</summary>
    public void Record(DateTimeOffset now, int reads, DateOnly? readThrough, string evidence) =>
        _last = (now, reads, readThrough, evidence);
}
