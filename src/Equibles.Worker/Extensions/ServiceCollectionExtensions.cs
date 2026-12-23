using Equibles.Core.AutoWiring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.Worker.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddWorkerServices(this IServiceCollection services)
    {
        services.AddOptions();
        services.TryAddSingleton<WorkerCycleGate>();
        services.AutoWireServicesFrom<TickerMapService>();
        return services;
    }
}
