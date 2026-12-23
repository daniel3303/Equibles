using Equibles.Integrations.Sec.Contracts;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.Sec.HostedService.Extensions;

public static class SecArchiveServiceCollectionExtensions
{
    /// <summary>Registers the archive entry points on top of the existing SEC services.</summary>
    public static IServiceCollection AddSecArchiveStorage(this IServiceCollection services)
    {
        services.TryAddScoped<ISecEdgarArchiveEnumerator>(provider =>
            (ISecEdgarArchiveEnumerator)provider.GetRequiredService<ISecEdgarClient>()
        );
        services.TryAddScoped<ISecEdgarStorageAwareArchiveEnumerator>(provider =>
            (ISecEdgarStorageAwareArchiveEnumerator)provider.GetRequiredService<ISecEdgarClient>()
        );
        services.TryAddScoped<DocumentPersistenceService>();
        services.TryAddScoped<SecArchiveDocumentStore>();
        services.TryAddScoped<SecArchiveStorage>();
        services.TryAddScoped<SecArchiveMessageSender>();
        return services;
    }
}
