using Equibles.Core.AutoWiring;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// When this process last judged every candidate (<see cref="LateCusipQuarterService"/>) and how far
/// the archives were read then. It is lost with the process, so the first pass after a start is a full
/// one.
/// </summary>
[Service(ServiceLifetime.Singleton)]
public class LateCusipPassMemory
{
    // The splits, the candidates and the rule can change without another archive being read.
    private static readonly TimeSpan LongestRest = TimeSpan.FromHours(24);

    private (DateTimeOffset At, int Reads, DateOnly? ReadThrough)? _last;

    /// <param name="reads">How many reads are stored.</param>
    /// <param name="readThrough">The greatest day of any of them.</param>
    public bool IsDue(DateTimeOffset now, int reads, DateOnly? readThrough) =>
        _last is not { } last
        || (last.Reads, last.ReadThrough) != (reads, readThrough)
        || now - last.At >= LongestRest;

    /// <summary>Records a pass that covered every candidate.</summary>
    public void Record(DateTimeOffset now, int reads, DateOnly? readThrough) =>
        _last = (now, reads, readThrough);
}
