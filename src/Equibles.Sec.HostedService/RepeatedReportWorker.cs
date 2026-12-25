using System.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Marks the repeated European reports already stored, once a day. New documents are marked as they are
/// saved; this also picks up what a save cannot see, such as a page captured later or a text the
/// normalization backfill found unchanged.
/// </summary>
public class RepeatedReportWorker : BaseScraperWorker
{
    // This many reports in a row failing is the database or the file store, not the reports.
    private const int MaxFailuresInARow = 5;

    private readonly IOptionsMonitor<RepeatedReportOptions> _options;

    protected override string WorkerName => "Repeated reports";

    protected override TimeSpan SleepInterval => TimeSpan.FromDays(1);

    protected override ErrorSource ErrorSource => ErrorSource.DocumentScraper;

    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(15);

    public RepeatedReportWorker(
        ILogger<RepeatedReportWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptionsMonitor<RepeatedReportOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options;
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        if (!_options.CurrentValue.MarkStored)
        {
            Logger.LogDebug("The pass over repeated reports is off; skipping cycle.");
            return;
        }

        List<ReportKey> reports;
        await using (var scope = ScopeFactory.CreateAsyncScope())
            reports = await scope
                .ServiceProvider.GetRequiredService<RepeatedReportRepository>()
                .GetReportsWithCopies()
                .ToListAsync(stoppingToken);

        var (repeated, rebuilt, apart, failed, failedInARow) = (0, 0, 0, 0, 0);
        foreach (var report in reports)
        {
            try
            {
                await using var scope = ScopeFactory.CreateAsyncScope();
                var repository =
                    scope.ServiceProvider.GetRequiredService<RepeatedReportRepository>();
                await using var transaction = await repository.CreateTransaction(
                    IsolationLevel.ReadCommitted,
                    stoppingToken
                );
                var result = await scope
                    .ServiceProvider.GetRequiredService<RepeatedReportMarker>()
                    .Mark(report, rebuildOlderTexts: true, stoppingToken);
                await transaction.CommitAsync(stoppingToken);
                repeated += result.Repeated;
                rebuilt += result.SentToRebuild;
                apart += result.LeftApart;
                failedInARow = 0;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                failed++;
                Logger.LogWarning(
                    exception,
                    "Comparing the copies of a report failed: company {EquityIssuerId}, {DocumentType}, {ReportingForDate}.",
                    report.EquityIssuerId,
                    report.DocumentType.Value,
                    report.ReportingForDate
                );
                if (++failedInARow == MaxFailuresInARow)
                    throw;
            }
        }

        Logger.LogInformation(
            "Repeated reports compared. Reports: {Reports}, Repeated: {Repeated}, SentToRebuild: {SentToRebuild}, Failed: {Failed}, LeftApart: {LeftApart}",
            reports.Count,
            repeated,
            rebuilt,
            failed,
            apart
        );
    }
}
