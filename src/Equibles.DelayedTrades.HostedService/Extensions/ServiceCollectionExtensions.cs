using System.Net;
using Equibles.Core.AutoWiring;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;
using Equibles.Integrations.Gpw.SessionResults;
using Equibles.Integrations.Xetra.DelayedTrades;

namespace Equibles.DelayedTrades.HostedService.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDelayedTradesWorker(this IServiceCollection services)
    {
        services.AutoWireServicesFrom<DelayedTradeImportService>();
        AddSourceClient<EuronextDelayedTradeSource>(services, TimeSpan.FromMinutes(3));
        services.AddTransient<IDelayedTradeSource>(provider =>
            provider.GetRequiredService<EuronextDelayedTradeSource>()
        );
        AddSourceClient<XetraDelayedTradeSource>(services, TimeSpan.FromMinutes(3));
        services.AddTransient<IDelayedTradeSource>(provider =>
            provider.GetRequiredService<XetraDelayedTradeSource>()
        );
        AddSourceClient<GpwSessionResultsSource>(services, TimeSpan.FromMinutes(2));
        services.AddTransient<ISessionResultsSource>(provider =>
            provider.GetRequiredService<GpwSessionResultsSource>()
        );
        services.AddHostedService<DelayedTradeScraperWorker>();
        return services;
    }

    // Never followed off its origin; each client checks the final request URI itself, and the Xetra one follows
    // its storage redirect by hand after checking where it points.
    private static void AddSourceClient<TClient>(IServiceCollection services, TimeSpan timeout)
        where TClient : class =>
        services
            .AddHttpClient<TClient>(client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Equibles/1.0");
                client.Timeout = timeout;
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
                new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.All,
                }
            );
}
