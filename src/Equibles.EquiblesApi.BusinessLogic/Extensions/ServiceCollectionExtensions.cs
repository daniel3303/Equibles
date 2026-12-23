using Equibles.Core.AutoWiring;
using Equibles.Integrations.EquiblesApi;
using Equibles.Integrations.EquiblesApi.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.EquiblesApi.BusinessLogic.Extensions;

public static class ServiceCollectionExtensions
{
    // The Equibles account sign-in and API client, shared by the web (Connect button) and the worker (price sync).
    public static IServiceCollection AddEquiblesApiAccount(this IServiceCollection services)
    {
        services.AddHttpClient<IEquiblesApiClient, EquiblesApiClient>();
        services.AddHttpClient<IEquiblesAccountClient, EquiblesAccountClient>();
        services.AutoWireServicesFrom<EquiblesAccountConnectionManager>();
        return services;
    }
}
