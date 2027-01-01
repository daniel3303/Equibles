using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.Sec.FinancialFacts.Repositories.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="FinancialConceptCatalog"/> as a singleton so standard-taxonomy
    /// lookups in <see cref="FinancialConceptRepository"/> are served from memory. Opt-in
    /// per host so test hosts reusing a database across resets can omit or invalidate it.
    /// </summary>
    public static IServiceCollection AddFinancialConceptCatalog(this IServiceCollection services)
    {
        services.TryAddSingleton<FinancialConceptCatalog>();
        return services;
    }
}
