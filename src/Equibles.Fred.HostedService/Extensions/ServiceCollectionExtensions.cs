using Equibles.Core.AutoWiring;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.HostedService.UsSchedules;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Fred.HostedService.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddFredWorker(this IServiceCollection services)
    {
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
        services.AddHttpClient(
            Ecb.EcbExchangeRateImportService.ClientName,
            client =>
            {
                client.Timeout = TimeSpan.FromMinutes(2);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Equibles/1.0");
            }
        );
        services.AddHostedService<Ecb.EcbExchangeRateWorker>();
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
