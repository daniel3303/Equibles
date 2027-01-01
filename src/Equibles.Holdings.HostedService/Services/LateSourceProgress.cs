using Equibles.Core.AutoWiring;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Where to continue after an unreadable source. No cursor certifies completion: the durable
/// worklist is still the absence of a recorded leg. Wrap at the end so skipped books retry.
/// </summary>
[Service(ServiceLifetime.Singleton)]
public sealed class LateSourceProgress
{
    internal DateOnly? ArchiveThrough { get; set; }
    internal (DateOnly Filed, string Accession)? RealtimeAfter { get; set; }
}
