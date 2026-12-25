using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.HostedService;

/// <summary>
/// Reads each recent earnings release once for the statement figures it states before the 10-Q or
/// 10-K, and each release of a longer window once for the fourth quarter it states. The two are
/// marked apart, so reading the quarter never replaces a figure already placed. Then it looks up the
/// fourth quarters of revenue of restated years, some issuers a cycle.
/// </summary>
public class ReleaseStatementsWorker : BaseScraperWorker
{
    private readonly ReleaseStatementsOptions _options;

    // Consecutive failures that end a cycle: the cause is then the database or the file store,
    // not the releases, and the rest of the batch is left untouched for the next cycle.
    private const int OutageFailures = 3;

    private readonly ReleaseReadBackoff _backoff = new();

    // Where the sweep over restated years stands; it starts again the day after it reached the last issuer.
    private Guid _revenueCursor = Guid.Empty;
    private DateOnly? _revenueSweptOn;

    protected override string WorkerName => "Earnings release statements";
    protected override TimeSpan SleepInterval { get; }
    protected override ErrorSource ErrorSource => ErrorSource.FinancialFactsScraper;

    // Let the filing sweeps land the day's documents first after a deploy.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(5);

    protected override bool UsesCycleGate => true;

    public ReleaseStatementsWorker(
        ILogger<ReleaseStatementsWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<ReleaseStatementsOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options.Value;
        SleepInterval = TimeSpan.FromMinutes(Math.Max(1, _options.SleepIntervalMinutes));
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await ReadReleases(stoppingToken);
        await LookUpRestatedRevenue(stoppingToken);
    }

    private async Task LookUpRestatedRevenue(CancellationToken stoppingToken)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (_options.RevenueIssuersPerCycle <= 0 || _revenueSweptOn == today)
            return;

        await using var scope = ScopeFactory.CreateAsyncScope();
        var (page, restated) = await scope
            .ServiceProvider.GetRequiredService<ReleaseStatedRevenueService>()
            .NextIssuers(_revenueCursor, _options.RevenueIssuersPerCycle, stoppingToken);
        var lookedUp = 0;
        var failuresInARow = 0;
        foreach (var issuerId in restated)
        {
            stoppingToken.ThrowIfCancellationRequested();
            await using var issuerScope = ScopeFactory.CreateAsyncScope();
            try
            {
                lookedUp += await issuerScope
                    .ServiceProvider.GetRequiredService<ReleaseStatedRevenueService>()
                    .LookUp(issuerId, stoppingToken);
                failuresInARow = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(
                    ex,
                    "Release revenue lookup failed for issuer {IssuerId}.",
                    issuerId
                );
                await ErrorReporter.Report(
                    ErrorSource,
                    "ReleaseStatements.LookUpRevenue",
                    ex,
                    $"issuerId: {issuerId}"
                );
                // The page is asked for again on the next cycle.
                if (++failuresInARow >= OutageFailures)
                    return;
            }
        }

        if (lookedUp > 0)
            Logger.LogInformation(
                "Release revenue lookup: {Years} restated year(s) of {Issuers} issuer(s) looked up.",
                lookedUp,
                restated.Count
            );
        if (page.Count == _options.RevenueIssuersPerCycle)
        {
            _revenueCursor = page[^1];
            return;
        }
        _revenueCursor = Guid.Empty;
        _revenueSweptOn = today;
    }

    private async Task ReadReleases(CancellationToken stoppingToken)
    {
        var batchSize = Math.Max(1, _options.BatchSize);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var figuresSince = today.AddDays(-_options.LookbackDays);
        var since = today.AddDays(
            -Math.Max(_options.LookbackDays, _options.StatedQuarterLookbackDays)
        );

        while (!stoppingToken.IsCancellationRequested)
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
            var reads = scope.ServiceProvider.GetRequiredService<ReleaseStatementReadRepository>();
            var reader = scope.ServiceProvider.GetRequiredService<ReleaseStatementReadService>();

            var waiting = _backoff.Waiting(DateTime.UtcNow);
            var batch = await Unread(documents, reads, since, figuresSince)
                .Where(release => !waiting.Contains(release.Id))
                .OrderByDescending(release => release.ReportingDate)
                .Take(batchSize)
                .ToListAsync(stoppingToken);
            if (batch.Count == 0)
                return;

            var figures = 0;
            var failuresInARow = 0;
            foreach (var release in batch)
            {
                stoppingToken.ThrowIfCancellationRequested();
                try
                {
                    if (
                        release.ReportingDate >= figuresSince
                        && !await reads
                            .GetCurrent()
                            .AnyAsync(read => read.DocumentId == release.Id, stoppingToken)
                    )
                        figures += await reader.Read(release, stoppingToken);
                    else if (await reader.ReadStatedQuarter(release, stoppingToken))
                        figures++;
                    _backoff.Succeeded(release.Id);
                    failuresInARow = 0;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _backoff.Failed(release.Id, DateTime.UtcNow);
                    reads.ClearChangeTracker();
                    Logger.LogWarning(
                        ex,
                        "Earnings release statements read failed for document {DocumentId} ({Accession}).",
                        release.Id,
                        release.AccessionNumber
                    );
                    await ErrorReporter.Report(
                        ErrorSource,
                        "ReleaseStatements.Read",
                        ex,
                        $"documentId: {release.Id}, accession: {release.AccessionNumber}"
                    );
                    if (++failuresInARow >= OutageFailures)
                        return;
                }
            }

            Logger.LogInformation(
                "Earnings release statements cycle: {Releases} release(s) read, {Figures} figure(s) placed.",
                batch.Count,
                figures
            );

            if (batch.Count < batchSize)
                return;
        }
    }

    /// <summary>
    /// Stored earnings releases filed since the date whose stated quarter is not read, and those
    /// filed since <paramref name="figuresSince"/> whose statement figures are not.
    /// </summary>
    internal static IQueryable<Document> Unread(
        DocumentRepository documents,
        ReleaseStatementReadRepository reads,
        DateOnly since,
        DateOnly figuresSince
    )
    {
        var figuresRead = reads.GetCurrent();
        var quarterRead = reads.GetStatedQuarterCurrent();
        return documents
            .GetEarningsReleasesSince(since)
            .Where(release =>
                release.LineCount > 0
                && (
                    !quarterRead.Any(read => read.DocumentId == release.Id)
                    || (
                        release.ReportingDate >= figuresSince
                        && !figuresRead.Any(read => read.DocumentId == release.Id)
                    )
                )
            );
    }
}
