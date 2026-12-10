using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;

namespace Equibles.Sec.HostedService;

// Reads the labels and ESMA anchors of ESEF reports' own concepts; a cycle is a small batch of ranged package reads.
public class EsefTaxonomyAnchorWorker(
    ILogger<EsefTaxonomyAnchorWorker> logger,
    IServiceScopeFactory scopeFactory,
    ErrorReporter errorReporter
) : BaseScraperWorker(logger, scopeFactory, errorReporter)
{
    protected override string WorkerName => "ESEF taxonomy anchors";
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
    protected override ErrorSource ErrorSource => ErrorSource.EsefReportScraper;

    // Staggered after the report scraper, whose captures it reads.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(19);

    protected override bool UsesCycleGate => true;
    protected override bool SkipStartupCycleWhenFresh => true;

    protected override Task DoWork(CancellationToken stoppingToken) =>
        RunImport<EsefTaxonomyAnchorService>(stoppingToken);
}
