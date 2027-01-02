using Equibles.Core.AutoWiring;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.Sec.FinancialFacts.HostedService.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddFilingPresentationReplay(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<InlineXbrlParser>();
        services.AddScoped<FilingPresentationReplay>();
        services
            .AddOptions<FilingPresentationReplayOptions>()
            .BindConfiguration(FilingPresentationReplayOptions.SectionName);
        services.AddHostedService<FilingPresentationReplayWorker>();
        return services;
    }

    public static IServiceCollection AddSecFinancialFactsWorker(this IServiceCollection services)
    {
        services.AutoWireServicesFrom<FinancialFactsImportService>();
        // The XBRL parsers live in the BusinessLogic assembly; wire them so the
        // dimensional-fact extraction sweep can resolve them.
        services.AutoWireServicesFrom<InlineXbrlParser>();
        services.AddHostedService<FinancialFactsScraperWorker>();
        services.AddHostedService<ConceptMetadataWorker>();
        services.AddHostedService<XbrlFactsExtractionWorker>();
        services.AddHostedService<ReportedStatementsCaptureWorker>();
        services.AddHostedService<ReportedStatementsParseWorker>();
        services.AddHostedService<SplitShareCountEvidenceWorker>();
        services.AddHostedService<ReleaseStatementsWorker>();
        services.AddHostedService<PrintedMoneyScaleCheckWorker>();
        return services;
    }
}
