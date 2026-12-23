using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;

namespace Equibles.Sec.HostedService;

public class SecScraperWorker : BaseScraperWorker
{
    private readonly IConfiguration _configuration;

    protected override string WorkerName => "SEC filing scraper";
    protected override TimeSpan SleepInterval => TimeSpan.FromSeconds(10);
    protected override ErrorSource ErrorSource => ErrorSource.DocumentScraper;
    protected override bool PacedOnStartup => false;

    // Staggered so the SEC scrapers don't drain the shared EDGAR request budget at
    // deploy time before the time-sensitive 13F real-time sweep (delay 0) runs.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(5);

    public SecScraperWorker(
        ILogger<SecScraperWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _configuration = configuration;
    }

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(
            _configuration,
            "SEC Filing Scraper",
            treatWhitespaceAsAbsent: true
        );

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var documentScraper = scope.ServiceProvider.GetRequiredService<IDocumentScraper>();
        var result = await documentScraper.ScrapeDocuments(stoppingToken);

        Logger.LogInformation(
            "Document scraping completed. Companies: {Companies}, Documents added: {Added}, Errors: {Errors}, Duration: {Duration}",
            result.CompaniesProcessed,
            result.DocumentsAdded,
            result.Errors,
            result.Duration
        );

        if (result.Errors > 0)
        {
            Logger.LogWarning("Scraping completed with {ErrorCount} errors", result.Errors);
        }
    }
}
