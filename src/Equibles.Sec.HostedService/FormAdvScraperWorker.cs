using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService;

public class FormAdvScraperWorker : BaseScraperWorker
{
    private readonly IConfiguration _configuration;

    protected override string WorkerName => "Form ADV scraper";
    protected override TimeSpan SleepInterval { get; }
    protected override ErrorSource ErrorSource => ErrorSource.FormAdvScraper;

    // Staggered behind the other SEC scrapers so they don't all drain the shared
    // EDGAR request budget at deploy time before the time-sensitive sweeps run.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(7);
    protected override bool SkipStartupCycleWhenFresh => true;

    public FormAdvScraperWorker(
        ILogger<FormAdvScraperWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FormAdvScraperOptions> options,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter)
    {
        SleepInterval = TimeSpan.FromHours(options.Value.SleepIntervalHours);
        _configuration = configuration;
    }

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(_configuration, "Form ADV Scraper", treatWhitespaceAsAbsent: true);

    // The roster history and the Schedule D archive backfill one download per cycle, a minute
    // apart, through the shared SEC limiter.
    protected override TimeSpan ContinuationInterval => TimeSpan.FromMinutes(1);

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var moreQueued = await scope
            .ServiceProvider.GetRequiredService<FormAdvImportService>()
            .ImportCycle(stoppingToken);
        if (moreQueued)
            RequestImmediateContinuation();
    }
}
