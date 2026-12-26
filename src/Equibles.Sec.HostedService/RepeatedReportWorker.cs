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

    private readonly TimeProvider _clock;
    private int _running;
    private readonly IOptionsMonitor<RepeatedReportOptions> _options;

    protected override string WorkerName => "Repeated reports";

    protected override TimeSpan SleepInterval => TimeSpan.FromDays(1);

    protected override ErrorSource ErrorSource => ErrorSource.DocumentScraper;

    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(15);

    public RepeatedReportWorker(
        ILogger<RepeatedReportWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptionsMonitor<RepeatedReportOptions> options,
        TimeProvider clock = null
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            return;
        try
        {
            await RunPass(stoppingToken);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task RunPass(CancellationToken stoppingToken)
    {
        var options = _options.CurrentValue;
        if (!options.MarkStored && !options.ListOnce)
        {
            Logger.LogDebug("The pass over repeated reports is off; skipping cycle.");
            return;
        }

        var scanStart = _clock.GetTimestamp();
        var batch = new ReportReplayBatch(DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime));
        var drain = new ReportReplayDrain(
            ScopeFactory,
            _clock,
            () => _options.CurrentValue.MarkStored,
            Logger
        );
        var (cleared, compared, repeated, apart) = (0, 0, 0, 0);
        var (failed, failedInARow, stale) = (0, 0, 0);
        var compare = options.MarkStored;
        var complete = false;
        TimeSpan? scanDuration = null;
        string reason = null;

        async Task Check(ReportLink link, ReportKey report)
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<RepeatedReportRepository>();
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
                return;
            }

            ArgumentNullException.ThrowIfNull(report);
            var result = await marker.Mark(report, rebuildOlderTexts: true, stoppingToken);
            await transaction.CommitAsync(stoppingToken);
            repeated += result.Repeated;
            apart += result.LeftApart;
            batch.Admit(result.Rebuilds);
        }

        async Task Process(ReportLink link, ReportKey report, bool retry = true)
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                await Check(link, report);
                failedInARow = 0;
            }
            catch (DbUpdateConcurrencyException)
                when (retry && report != null && !stoppingToken.IsCancellationRequested)
            {
                stale++;
                if (_options.CurrentValue.MarkStored)
                    await Process(null, report, retry: false);
                else
                    reason = "Disabled";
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
                else if (report != null)
                    Logger.LogWarning(
                        exception,
                        "Comparing the copies of a report failed: company {EquityIssuerId}, {DocumentType}, {ReportingForDate}.",
                        report.EquityIssuerId,
                        report.DocumentType.Value,
                        report.ReportingForDate
                    );
                if (++failedInARow == MaxFailuresInARow)
                {
                    reason = "ScanFailureLimit";
                    throw;
                }
            }
        }

        async Task Scan()
        {
            const int pageSize = 256;
            await using var scan = ScopeFactory.CreateAsyncScope();
            var reader = scan.ServiceProvider.GetRequiredService<RepeatedReportRepository>();
            // Page by link ID, including copies that left both European forms.
            Guid? after = null;
            while (true)
            {
                if (!_options.CurrentValue.MarkStored && !_options.CurrentValue.ListOnce)
                {
                    reason = "Disabled";
                    return;
                }
                var marks = reader.GetAll();
                if (after is { } id)
                    marks = marks.Where(mark => mark.DocumentId.CompareTo(id) > 0);
                var links = await reader
                    .GetLinks(marks.OrderBy(mark => mark.DocumentId).Take(pageSize))
                    .ToListAsync(stoppingToken);
                foreach (var link in links.Where(link => !link.Valid))
                {
                    if (!_options.CurrentValue.MarkStored && !_options.CurrentValue.ListOnce)
                    {
                        reason = "Disabled";
                        return;
                    }
                    await Process(link, null);
                }
                if (links.Count < pageSize)
                    break;
                after = links.Max(link => link.DocumentId);
            }

            if (!compare)
            {
                reason = "LinksOnly";
                return;
            }

            ReportKey cursor = null;
            while (_options.CurrentValue.MarkStored)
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
                {
                    if (!_options.CurrentValue.MarkStored)
                    {
                        reason = "Disabled";
                        return;
                    }
                    await Process(null, report);
                    compared++;
                }
                if (last)
                {
                    complete = failed == 0 && reason == null;
                    return;
                }
                cursor = reports[^1];
            }
            reason = "Disabled";
        }

        try
        {
            // Finish and dispose the scan before any pacing wait, including a stale retry.
            await Scan();
            scanDuration = _clock.GetElapsedTime(scanStart);
            if (reason == null)
                await drain.Run(batch, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            reason = "Cancelled";
            throw;
        }
        catch
        {
            reason ??= scanDuration == null ? "ScanError" : "ReplayError";
            throw;
        }
        finally
        {
            Logger.LogInformation(
                "Repeated reports checked. ScanComplete: {ScanComplete}, ScanDuration: {ScanDuration}, Cleared: {Cleared}, Reports: {Reports}, Repeated: {Repeated}, LeftApart: {LeftApart}, ScanFailed: {ScanFailed}, Eligible: {Eligible}, Truncated: {Truncated}, Starts: {Starts}, Attempted: {Attempted}, Changed: {Changed}, Unchanged: {Unchanged}, Parked: {Parked}, Skipped: {Skipped}, Stale: {Stale}, Failed: {Failed}, Deferred: {Deferred}, StopReason: {StopReason}",
                complete,
                scanDuration ?? _clock.GetElapsedTime(scanStart),
                cleared,
                compared,
                repeated,
                apart,
                failed,
                batch.Eligible,
                batch.Truncated,
                drain.Starts,
                drain.Attempted,
                drain.Changed,
                drain.Unchanged,
                drain.Parked,
                drain.Skipped,
                stale + drain.Stale,
                failed + drain.Failed,
                complete ? drain.Deferred(batch) : (int?)null,
                reason ?? drain.StopReason
            );
        }
    }
}
