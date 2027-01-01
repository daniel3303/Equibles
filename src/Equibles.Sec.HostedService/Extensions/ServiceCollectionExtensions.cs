using System.Net;
using Equibles.CommonStocks.BusinessLogic.Websites;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.XbrlFilings;
using Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Equibles.Sec.HostedService.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSecWorker(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AutoWireServicesFrom<DocumentManager>();
        services.AutoWireServicesFrom<Equibles.Integrations.Sec.SecEdgarClient>();
        services.TryAddScoped<CusipHandoverEvidenceLoader>();
        services.TryAddScoped<CusipHandoverFilingLists>();
        services.TryAddScoped(provider =>
            (ISecFullTextSearchClient)provider.GetRequiredService<ISecEdgarClient>()
        );

        // The European filing index and the reports it addresses. The client paces itself and never follows
        // a redirect off its origin; the timeout is generous because one report ran to 125 MB.
        services
            .AddHttpClient<XbrlFilingsClient>(client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Equibles/1.0");
                client.Timeout = TimeSpan.FromMinutes(20);
            })
            .ConfigurePrimaryHttpMessageHandler(() =>
                new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.All,
                }
            );

        services.AddScoped<IFilingProcessor, InsiderTradingFilingProcessor>();
        services.AddScoped<IFilingProcessor, Form144FilingProcessor>();
        services.AddScoped<IFilingProcessor, FormDFilingProcessor>();
        services.AddScoped<IFilingProcessor, NCenFilingProcessor>();
        services.AddScoped<IFilingProcessor, NportFilingProcessor>();
        services.AddScoped<RepeatedReportMarker>();
        services.AddScoped<RepeatedReportReplay>();
        services.AddScoped<DocumentPersistenceService>();
        services.AddScoped<IDocumentPersistenceService>(provider =>
            provider.GetRequiredService<DocumentPersistenceService>()
        );
        services.AddScoped<ICompanySyncService, CompanySyncService>();
        services.AddScoped<XbrlEnvelopeCaptureService>();
        services.AddScoped<AsFiledHtmlCaptureService>();
        services.AddScoped<AsFiledHtmlBackfillService>();
        services.AddScoped<XbrlDocumentSetRecaptureService>();
        services.AddScoped<DocumentNormalizationBackfillService>();
        services.AddScoped<FilingTableLossCheckService>();
        services.AddScoped<FilingTextReplacementService>();
        services.AddScoped<DocumentImageService>();
        services.AddScoped<FilingItemsBackfillService>();
        services.AddScoped<InsiderTradingPlanReadService>();
        services.AddScoped<ChunkTickerConvergenceService>();
        services.AddScoped<ChunkReplayService>();
        services.AddOptions<ChunkReplayOptions>().BindConfiguration(ChunkReplayOptions.SectionName);
        services.AddScoped<IDocumentScraper, DocumentScraper>();
        services.AddScoped<IFilingDiscoveryService, FilingDiscoveryService>();
        // Primary IWebsiteSource (consumed by the CommonStocks website discovery
        // worker): the website disclosure mandated in the stocks' own stored filings.
        services.AddScoped<IWebsiteSource, FilingsWebsiteSource>();

        services.AddHostedService<SecScraperWorker>();
        services.AddHostedService<DocumentChunkWorker>();
        services.AddHostedService<DocumentProcessorWorker>();
        services.AddHostedService<FtdScraperWorker>();
        services.AddHostedService<CusipEvidenceWorker>();
        services.AddHostedService<FormAdvScraperWorker>();
        services.AddHostedService<AsFiledHtmlBackfillWorker>();
        services.AddHostedService<XbrlDocumentSetRecaptureWorker>();
        services.AddHostedService<DocumentNormalizationBackfillWorker>();
        services.AddHostedService<RepeatedReportWorker>();
        services.AddHostedService<FilingTableLossCheckWorker>();
        services.AddHostedService<FilingTextReplacementWorker>();
        services.AddHostedService<FilingItemsBackfillWorker>();
        services.AddHostedService<InsiderFilingReprocessWorker>();
        services.AddHostedService<Form144FilerCikBackfillWorker>();
        services.AddHostedService<InsiderTradingPlanWorker>();
        services.AddHostedService<NportFilingReprocessWorker>();
        services.AddHostedService<NCenFilingReprocessWorker>();
        services.AddHostedService<NportRealtimeWorker>();
        services.AddHostedService<CrowdfundingOfferingWorker>();
        services.AddHostedService<FormDMarketWideWorker>();
        services.AddHostedService<NCenDataSetWorker>();
        services.AddHostedService<FundSeriesRefreshWorker>();
        services.AddHostedService<IssuerRegistrantProfileRefreshWorker>();
        services.AddHostedService<ChunkTickerConvergenceWorker>();
        services.AddHostedService<ChunkReplayWorker>();
        services.AddHostedService<EsefReportScraperWorker>();
        services.AddHostedService<EsefTaxonomyAnchorWorker>();

        return services;
    }
}
