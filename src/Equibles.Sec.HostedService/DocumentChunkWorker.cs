using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;

namespace Equibles.Sec.HostedService;

// Text search needs only chunks. It must keep draining even when the cycle gate is full
// or a vector request is still in flight.
public class DocumentChunkWorker(
    ILogger<DocumentChunkWorker> logger,
    IServiceScopeFactory scopeFactory,
    ErrorReporter errorReporter
) : BaseScraperWorker(logger, scopeFactory, errorReporter)
{
    protected override string WorkerName => "Document chunking";
    protected override TimeSpan SleepInterval => TimeSpan.FromSeconds(15);
    protected override ErrorSource ErrorSource => ErrorSource.DocumentProcessor;
    protected override bool PacedOnStartup => false;

    // A transient content store outage can fail an entire batch. With backoff capped at
    // 15 seconds, report only after about five minutes of consecutive failures.
    protected override int ErrorReportThreshold => 20;

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!await ChunkDocumentBatch(stoppingToken))
                break;
        }
    }

    protected virtual async Task<bool> ChunkDocumentBatch(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var documentManager = scope.ServiceProvider.GetRequiredService<DocumentManager>();
        return await documentManager.ChunkDocumentBatch(stoppingToken);
    }
}
