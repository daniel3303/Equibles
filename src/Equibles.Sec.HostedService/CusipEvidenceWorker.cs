using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Lists the numbers no record holds, searches SEC for the ownership filings that name them, and
/// judges them on the stored evidence. It
/// has a worker of its own because the fails scraper runs once a day and skips the cycle after a
/// restart; here each start goes on where the last one stopped.
/// </summary>
public class CusipEvidenceWorker(
    ILogger<CusipEvidenceWorker> logger,
    IServiceScopeFactory scopeFactory,
    ErrorReporter errorReporter,
    IConfiguration configuration
) : BaseScraperWorker(logger, scopeFactory, errorReporter)
{
    protected override string WorkerName => "CUSIP evidence";

    // Also what spaces two passes of searches; a backlog waits for it like everything else.
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
    protected override ErrorSource ErrorSource => ErrorSource.FtdScraper;

    // Behind the other SEC workers, whose data is needed sooner.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(8);

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(configuration, "CUSIP evidence", treatWhitespaceAsAbsent: true);

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        try
        {
            await scope
                .ServiceProvider.GetRequiredService<CusipCandidateService>()
                .Refresh(stoppingToken);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            // The stored candidates can still be searched for.
            Logger.LogError(exception, "CUSIP evidence: finding the candidates failed");
            await ErrorReporter.Report(ErrorSource, "CusipEvidence.Candidates", exception);
        }
        await scope
            .ServiceProvider.GetRequiredService<CusipSubjectSearchService>()
            .Read(stoppingToken);
        await scope
            .ServiceProvider.GetRequiredService<CusipCandidateVerdictService>()
            .Refresh(stoppingToken);
    }
}
