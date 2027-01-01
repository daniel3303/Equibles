using Equibles.Core.AutoWiring;
using Equibles.Fred.HostedService.NewYorkFed;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.HostedService.UsSchedules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.Fred.HostedService.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddFredForwardFigures(this IServiceCollection services)
    {
        services.TryAddScoped<IFredForwardFigureWriter, FredForwardFigureWriter>();
        return services;
    }

    public static IServiceCollection AddFredWorker(this IServiceCollection services)
    {
        services.AddFredForwardFigures();
        services.AutoWireServicesFrom<FredImportService>();
        services.AutoWireServicesFrom<Equibles.Integrations.Fred.FredClient>();

        services.AddHostedService<FredScraperWorker>();
        // Registered here because [Service] keeps one implementation per interface.
        services.AddScoped<IUsReleaseSchedule, BeaReleaseSchedule>();
        services.AddScoped<IUsReleaseSchedule, CensusReleaseSchedule>();
        services.AddScoped<IUsReleaseSchedule, FederalReserveReleaseSchedule>();
        services.AddScoped<IUsReleaseSchedule, FomcMeetingSchedule>();
        services.AddHttpClient(
            UsReleaseScheduleReader.ClientName,
            client =>
            {
                client.Timeout = TimeSpan.FromMinutes(2);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Equibles/1.0");
            }
        );
        services.AddHttpClient(
            Canada.CanadianIndicatorImportService.ClientName,
            client =>
            {
                client.Timeout = TimeSpan.FromMinutes(2);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Equibles/1.0");
            }
        );
        services.AddHostedService<Canada.CanadianIndicatorWorker>();
        services.AddScoped<NewYorkFedNowcastImportService>();
        services
            .AddHttpClient(
                NewYorkFedNowcastImportService.ClientName,
                client =>
                {
                    client.Timeout = TimeSpan.FromMinutes(2);
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("Equibles/1.0");
                }
            )
            .ConfigurePrimaryHttpMessageHandler(() =>
                new HttpClientHandler { AllowAutoRedirect = false }
            );
        services.AddHostedService<NewYorkFedNowcastWorker>();
        services.AddHttpClient(Ecb.EcbDataPortal.ClientName, Ecb.EcbDataPortal.ConfigureClient);
        services.AddHostedService<Ecb.EcbExchangeRateWorker>();
        services.AddHostedService<Ecb.EcbInterestRateWorker>();
        services.AddHttpClient(
            Bcrp.BcrpSeriesImportService.ClientName,
            client =>
            {
                client.Timeout = TimeSpan.FromMinutes(2);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Equibles/1.0");
            }
        );
        services.AddHostedService<Bcrp.BcrpSeriesWorker>();

        return services;
    }
}
