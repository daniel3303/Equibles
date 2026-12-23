using Equibles.Integrations.Sec.Contracts;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.Sec.HostedService.Extensions;

public static class SecArchiveServiceCollectionExtensions
{
    /// <summary>
    /// Registers the archive entry points on top of the existing SEC services. It starts no work:
    /// a host that wants slices runs its own worker and supplies the selections.
    /// </summary>
    public static IServiceCollection AddSecArchiveStorage(this IServiceCollection services)
    {
        services.TryAddScoped<ISecEdgarArchiveEnumerator>(provider =>
            (ISecEdgarArchiveEnumerator)provider.GetRequiredService<ISecEdgarClient>()
        );
        services.TryAddScoped<ISecEdgarStorageAwareArchiveEnumerator>(provider =>
            (ISecEdgarStorageAwareArchiveEnumerator)provider.GetRequiredService<ISecEdgarClient>()
        );
        services.TryAddScoped<ISecEdgarArchiveSliceEnumerator>(provider =>
            (ISecEdgarArchiveSliceEnumerator)provider.GetRequiredService<ISecEdgarClient>()
        );
        // One per process: the scraper announces its live work through the instance slices read.
        services.TryAddSingleton<ISecArchiveWorkSignal, SecArchiveWorkSignal>();
        services.TryAddScoped<SecArchiveProgressRepository>();
        services.TryAddScoped<SecSubmissionPartyRepository>();
        services.TryAddScoped<DocumentPersistenceService>();
        services.TryAddScoped<SecArchiveDocumentStore>();
        services.TryAddScoped<SecArchiveStorage>();
        services.TryAddScoped<SecArchiveMessageSender>();
        return services;
    }
}
