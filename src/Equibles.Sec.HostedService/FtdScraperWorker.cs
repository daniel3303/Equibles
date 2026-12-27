using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService;

public class FtdScraperWorker : BaseScraperWorker
{
    private readonly IConfiguration _configuration;
    private readonly WorkerOptions _workerOptions;

    protected override string WorkerName => "FTD scraper";
    protected override TimeSpan SleepInterval { get; }
    protected override ErrorSource ErrorSource => ErrorSource.FtdScraper;

    // Staggered so the SEC scrapers don't drain the shared EDGAR request budget at
    // deploy time before the time-sensitive 13F real-time sweep (delay 0) runs.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(6);
    protected override bool SkipStartupCycleWhenFresh => true;

    public FtdScraperWorker(
        ILogger<FtdScraperWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FtdScraperOptions> options,
        IOptions<WorkerOptions> workerOptions,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter)
    {
        SleepInterval = TimeSpan.FromHours(options.Value.SleepIntervalHours);
        _workerOptions = workerOptions.Value;
        _configuration = configuration;
    }

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(_configuration, "FTD Scraper", treatWhitespaceAsAbsent: true);

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();

        // Cold-start guard (GH-851): the SEC CompanySync may not have populated
        // CommonStock yet. If the tracked universe is empty the FTD import would
        // match nothing and seed no CUSIPs, starving the Holdings pipeline for a
        // whole 24h cycle. Skip and retry soon instead.
        var tickerMapService = scope.ServiceProvider.GetRequiredService<TickerMapService>();
        var tickerMap = await tickerMapService.Build(_workerOptions.TickersToSync, stoppingToken);
        if (tickerMap.Count == 0)
        {
            Logger.LogInformation(
                "FTD scraper: tracked stock universe is empty (company sync pending) — skipping; will retry soon"
            );
            RequestRetrySoon();
            return;
        }

        var ftdService = scope.ServiceProvider.GetRequiredService<FtdImportService>();
        await ftdService.Import(stoppingToken);

        // Then a bounded slice of the archive sweep that recovers CUSIPs retired before
        // this pipeline first ran — the live import above can only witness retirements
        // that happen while it is running.
        await ftdService.BackfillRetiredCusips(stoppingToken);

        // Newly materialized inactive identities have no CUSIP yet. Resolve them from the
        // authoritative SEC symbol+CUSIP archive before Holdings retries historical filings.
        await ftdService.BackfillInactiveCusips(stoppingToken);

        // A presentation holding a retired sibling class's CUSIP heals from stored SEC evidence,
        // because a fully delisted issuer never reappears in a live replay month.
        await ftdService.ReconcileRetiredSiblingCusips(stoppingToken);

        // A CUSIP-less presentation whose retired predecessor ticker still holds the CUSIP takes it
        // once stored fails spans show it trading under the new ticker after the retirement.
        await ftdService.ReconcileRenamedPredecessorCusips(stoppingToken);

        // A CUSIP held by one class while the fails file shows it trading as a co-registered
        // sibling moves to that sibling; bounded to one six-month read a week.
        await ftdService.ReconcileSiblingCusipsFromArchive(stoppingToken);

        // And the sibling-listing sweep: secondary tickers' CUSIPs (share classes, units)
        // recorded against the exact listed symbol so 13F lines filed under them resolve.
        var listedCusipBacklog = await ftdService.BackfillListedTickerCusips(stoppingToken);
        var listedSettlementBacklog = await ftdService.BackfillListedCusipSettlementDates(
            stoppingToken
        );

        // Those dates decide whether a number held under a former symbol is the main share's earlier one.
        var handoverBacklog =
            !listedSettlementBacklog && await JudgeCusipHandovers(scope, stoppingToken);
        if (!listedSettlementBacklog)
            await ConvertCusipHandovers(scope, stoppingToken);

        // The old data importer admitted primary symbols only. Replay a bounded, durable slice
        // until historical secondary ETF/listing FTD rows have been restored.
        var listedRecordBacklog = await ftdService.BackfillListedRecords(stoppingToken);

        if (listedCusipBacklog || listedSettlementBacklog || handoverBacklog || listedRecordBacklog)
            RequestImmediateContinuation();
    }

    // The verdicts change no identity, so a failure here must not keep the later passes from running.
    private async Task<bool> JudgeCusipHandovers(
        AsyncServiceScope scope,
        CancellationToken stoppingToken
    )
    {
        try
        {
            return await scope
                .ServiceProvider.GetRequiredService<CusipHandoverVerdictService>()
                .Refresh(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            Logger.LogError(ex, "FTD scraper: judging CUSIP handovers failed");
            await ErrorReporter.Report(ErrorSource, "FtdScraper.CusipHandoverVerdicts", ex);
            return false;
        }
    }

    // Each issuer commits by itself, so a failure here leaves nothing half done for the later passes.
    private async Task ConvertCusipHandovers(
        AsyncServiceScope scope,
        CancellationToken stoppingToken
    )
    {
        try
        {
            await scope
                .ServiceProvider.GetRequiredService<CusipHandoverConversionService>()
                .Convert(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            Logger.LogError(ex, "FTD scraper: converting proven CUSIPs failed");
            await ErrorReporter.Report(ErrorSource, "FtdScraper.CusipHandoverConversions", ex);
        }
    }
}
