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
        var options = _options.CurrentValue;
        if (!options.MarkStored && !options.ListOnce)
        {
            Logger.LogDebug("The pass over repeated reports is off; skipping cycle.");
            return;
        }

        var (cleared, compared, repeated, rebuilt, apart) = (0, 0, 0, 0, 0);
        var (failed, failedInARow) = (0, 0);

        async Task Process(ReportLink link, ReportKey report)
        {
            try
            {
                await using var scope = ScopeFactory.CreateAsyncScope();
                var repository =
                    scope.ServiceProvider.GetRequiredService<RepeatedReportRepository>();
                var marker = scope.ServiceProvider.GetRequiredService<RepeatedReportMarker>();
                await using var transaction = await repository.CreateTransaction(
                    IsolationLevel.ReadCommitted,
                    stoppingToken
                );
                if (link != null)
                {
                    var removed = await marker.ClearInvalid(link, stoppingToken);
                    await transaction.CommitAsync(stoppingToken);
                    if (removed)
                        cleared++;
                }
                else
                {
                    var result = await marker.Mark(report, rebuildOlderTexts: true, stoppingToken);
                    await transaction.CommitAsync(stoppingToken);
                    repeated += result.Repeated;
                    rebuilt += result.SentToRebuild;
                    apart += result.LeftApart;
                }
                failedInARow = 0;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                failed++;
                if (link != null)
                    Logger.LogWarning(
                        exception,
                        "Checking the mark from {Copy} to {Standing} failed.",
                        link.DocumentId,
                        link.StandingDocumentId
                    );
                else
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

        // Even a copy that left both European forms can still be hidden. Page by the mark's
        // own key so removing it cannot shift another copy past the cursor.
        const int pageSize = 256;
        await using var scan = ScopeFactory.CreateAsyncScope();
        var reader = scan.ServiceProvider.GetRequiredService<RepeatedReportRepository>();
        Guid? after = null;
        while (true)
        {
            var marks = reader.GetAll();
            if (after is { } id)
                marks = marks.Where(mark => mark.DocumentId.CompareTo(id) > 0);
            var links = await reader
                .GetLinks(marks.OrderBy(mark => mark.DocumentId).Take(pageSize))
                .ToListAsync(stoppingToken);
            foreach (var link in links.Where(link => !link.Valid))
                await Process(link, null);
            if (links.Count < pageSize)
                break;
            after = links.Max(link => link.DocumentId);
        }

        ReportKey cursor = null;
        while (options.MarkStored)
        {
            var reports = await reader
                .GetReportsWithCopies(cursor)
                .Take(pageSize + 1)
                .ToListAsync(stoppingToken);
            var last = reports.Count <= pageSize;
            if (!last)
            {
                // Leave both forms of the boundary period for the next page.
                var next = reports[^1];
                reports.RemoveAll(report =>
                    report.EquityIssuerId == next.EquityIssuerId
                    && report.ReportingForDate == next.ReportingForDate
                );
            }
            foreach (var report in reports)
                await Process(null, report);
            compared += reports.Count;
            if (last)
                break;
            cursor = reports[^1];
        }

        Logger.LogInformation(
            "Repeated reports checked. Cleared: {Cleared}, Reports: {Reports}, Repeated: {Repeated}, SentToRebuild: {SentToRebuild}, Failed: {Failed}, LeftApart: {LeftApart}",
            cleared,
            compared,
            repeated,
            rebuilt,
            failed,
            apart
        );
    }
}
