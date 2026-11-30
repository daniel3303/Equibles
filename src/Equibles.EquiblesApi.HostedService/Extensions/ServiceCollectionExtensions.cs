using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.EquiblesApi.BusinessLogic;
using Equibles.EquiblesApi.HostedService.Services;
using Equibles.Integrations.EquiblesApi;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.EquiblesApi.HostedService.Extensions;

public static class ServiceCollectionExtensions
{
    // The worker half of the Equibles price source; AddEquiblesApiAccount registers the parts the web shares.
    public static IServiceCollection AddEquiblesApiPriceWorker(this IServiceCollection services)
    {
        services.AddEquiblesApiAccount();
        services.AutoWireServicesFrom<EquiblesPriceSyncService>();
        // The capture managers that write dividends and splits, and the reconciliation that stamps them applied.
        services.AutoWireServicesFrom<StockSplitCaptureManager>();
        services.AddHostedService<EquiblesPriceSyncWorker>();
        return services;
    }

    public static IServiceCollection AddEquiblesApiAccount(this IServiceCollection services)
    {
        services.AutoWireServicesFrom<EquiblesApiClient>();
        services.AutoWireServicesFrom<EquiblesAccountConnectionManager>();
        return services;
    }
}
