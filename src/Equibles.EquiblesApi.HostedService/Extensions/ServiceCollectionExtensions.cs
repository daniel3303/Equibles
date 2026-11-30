using Equibles.CommonStocks.BusinessLogic.Websites;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.EquiblesApi.BusinessLogic.Extensions;
using Equibles.EquiblesApi.HostedService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.EquiblesApi.HostedService.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddEquiblesApiPriceWorker(this IServiceCollection services)
    {
        services.AddEquiblesApiAccount();
        services.TryAddSingleton(TimeProvider.System);
        services.AutoWireServicesFrom<EquiblesPriceSyncService>();
        // The capture managers that write dividends and splits, and the reconciliation that stamps them applied.
        services.AutoWireServicesFrom<StockSplitCaptureManager>();
        // The account's profile is a company-website source, as Yahoo's profile was when Yahoo synced prices.
        services.AddScoped<IWebsiteSource, EquiblesAccountWebsiteSource>();
        services.AddHostedService<EquiblesPriceSyncWorker>();
        return services;
    }
}
