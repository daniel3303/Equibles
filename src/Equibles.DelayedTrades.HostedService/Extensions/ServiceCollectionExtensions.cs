using System.Net;
using Equibles.Core.AutoWiring;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Esma;
using Equibles.Integrations.Euronext.DelayedTrades;
using Equibles.Integrations.Gleif;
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
        // An instrument's whole archive takes about half a minute; the source bounds each page itself.
        AddSourceClient<GpwSessionResultsSource>(services, TimeSpan.FromMinutes(5));
        services.AddTransient<ISessionResultsSource>(provider =>
            provider.GetRequiredService<GpwSessionResultsSource>()
        );
        services.AddTransient<IInstrumentHistorySource>(provider =>
            provider.GetRequiredService<GpwSessionResultsSource>()
        );
        AddSourceClient<EsmaTerminatedLineRegister>(services, TimeSpan.FromMinutes(2));
        services.AddTransient<ITerminatedLineRegister>(provider =>
            provider.GetRequiredService<EsmaTerminatedLineRegister>()
        );
        // The retired-line pass confirms issuers through the GLEIF client the directory worker registers; a host
        // without that worker gets its own.
        if (services.All(descriptor => descriptor.ServiceType != typeof(GleifIdentityClient)))
            AddSourceClient<GleifIdentityClient>(services, TimeSpan.FromMinutes(2));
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
