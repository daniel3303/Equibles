using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Reads the insider trading arrangements out of live captured 10-Q and 10-K filings (see
/// <see cref="InsiderTradingPlanReadService"/>), newest filing first. Selection is
/// version-stamped, so the first run drains the history, later cycles pick up each newly captured
/// report, and a reader version bump re-reads them all. A failing document is retried up to its
/// attempt ceiling and never holds up the rest.
/// </summary>
public class InsiderTradingPlanWorker : BaseScraperWorker
{
    private const int BatchSize = 100;

    protected override string WorkerName => "Insider trading plans";
    protected override ErrorSource ErrorSource => ErrorSource.InsiderTradingReprocess;
    protected override TimeSpan SleepInterval => TimeSpan.FromMinutes(30);

    // Stored envelopes only, so a backlog is worked through without the usual pause.
    protected override TimeSpan ContinuationInterval => TimeSpan.FromSeconds(5);

    // Let the live ingest land its captures first after a deploy.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(7);
    protected override bool SkipStartupCycleWhenFresh => true;

    public InsiderTradingPlanWorker(
        ILogger<InsiderTradingPlanWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter
    )
        : base(logger, scopeFactory, errorReporter) { }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        List<Guid> batch;
        await using (var scope = ScopeFactory.CreateAsyncScope())
        {
            var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
            batch = await SelectDueDocuments(documents)
                .OrderByDescending(d => d.ReportingDate)
                .ThenBy(d => d.Id)
                .Select(d => d.Id)
                .Take(BatchSize)
                .ToListAsync(stoppingToken);
        }
        if (batch.Count == 0)
            return;

        var stored = 0;
        foreach (var documentId in batch)
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                stored += await Read(documentId, stoppingToken);
            }
            // Shutdown mid-batch is not a document failure.
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                await RecordFailure(documentId, ex);
            }
        }

        Logger.LogInformation(
            "Insider trading plans cycle: {Documents} report(s) read, {Plans} plan row(s) stored.",
            batch.Count,
            stored
        );

        if (batch.Count == BatchSize)
            RequestImmediateContinuation();
    }

    internal static IQueryable<Document> SelectDueDocuments(DocumentRepository documents) =>
        InsiderTradingPlanReadService.SelectDue(documents.GetLiveDocuments());

    // One scope per document: its rows and its version stamp commit together, and a failure
    // leaves nothing half-tracked for the next document's save.
    private async Task<int> Read(Guid documentId, CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var reader = scope.ServiceProvider.GetRequiredService<InsiderTradingPlanReadService>();

        var document = await documents
            .GetAll()
            .Include(d => d.XbrlContent)
            .Include(d => d.Issuer)
            .FirstOrDefaultAsync(d => d.Id == documentId, stoppingToken);
        if (document == null)
            return 0;

        var stored = await reader.Read(document, stoppingToken);
        document.TradingPlansVersion = InsiderTradingPlanReadService.CurrentVersion;
        await documents.SaveChanges();
        return stored;
    }

    private async Task RecordFailure(Guid documentId, Exception exception)
    {
        Logger.LogWarning(
            exception,
            "Reading trading plans failed for document {DocumentId}; will retry.",
            documentId
        );
        await ErrorReporter.Report(
            ErrorSource,
            "InsiderTradingPlans.Read",
            exception,
            $"documentId: {documentId}"
        );

        await using var scope = ScopeFactory.CreateAsyncScope();
        var documents = scope.ServiceProvider.GetRequiredService<DocumentRepository>();
        var document = await documents.Get(documentId);
        if (document == null)
            return;
        document.TradingPlansAttempts++;
        await documents.SaveChanges();
    }
}
