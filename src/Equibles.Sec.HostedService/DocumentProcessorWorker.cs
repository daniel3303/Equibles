using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;

namespace Equibles.Sec.HostedService;

public class DocumentProcessorWorker : BaseScraperWorker
{
    protected override string WorkerName => "Document processor";
    protected override TimeSpan SleepInterval => TimeSpan.FromSeconds(15);
    protected override ErrorSource ErrorSource => ErrorSource.DocumentProcessor;
    protected override bool PacedOnStartup => false;

    // The embedding sidecar (vLLM) is recycled by autoheal and on every deploy, and then reloads
    // its model for a minute or two. During that window every embedding cycle faults ("no
    // embeddings produced — server likely down"); an all-fail chunking batch (blob store
    // unreachable) faults the same way. A faulted cycle backs off ~15s (ErrorBackoff is
    // capped at SleepInterval), so this many consecutive faults is roughly five minutes of solid
    // outage — comfortably past a normal reload. Below it the faults are transient and stay out of
    // the Errors page; only a genuinely sustained outage records a single row. Live "is it down"
    // visibility comes from the System Health probe + activity feed, not these rows.
    protected override int ErrorReportThreshold => 20;

    // The embedding frontier lives on the worker (a singleton) because the DocumentManager is
    // re-resolved from a fresh scope per batch. Chunking no longer needs a frontier: its partial
    // pending index makes every FIFO lookup bounded by the actual backlog.
    private readonly BackfillCursor _embeddingCursor = new(DocumentManager.EmbeddingCursorName);
    private readonly BackfillCursor _archiveEmbeddingCursor = new("archive-chunk-embedding");

    public DocumentProcessorWorker(
        ILogger<DocumentProcessorWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter
    )
        : base(logger, scopeFactory, errorReporter) { }

    // A text is in search once it is chunked; its embeddings only add the vector arm. Pending
    // filings are chunked before every embedding batch, so embedding cannot delay text search.
    // Return to the live queue between archive batches.
    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await ChunkPending(stoppingToken);
            // Text chunking stays nonblocking when other workers fill the gate.
            if (stoppingToken.IsCancellationRequested || !TryAcquireCycleGate(out var permit))
                break;

            using (permit)
            {
                if (await GenerateEmbeddingBatch(stoppingToken))
                    continue;
                if (
                    stoppingToken.IsCancellationRequested
                    || !await ProcessArchiveBatch(stoppingToken)
                )
                    break;
            }
        }
    }

    private async Task ChunkPending(CancellationToken stoppingToken)
    {
        var chunked = true;
        while (chunked && !stoppingToken.IsCancellationRequested)
        {
            chunked = await ChunkDocumentBatch(stoppingToken);
        }
    }

    protected virtual async Task<bool> ProcessArchiveBatch(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<DocumentManager>();
        return await manager.ProcessArchiveBatch(_archiveEmbeddingCursor, stoppingToken);
    }

    protected virtual async Task<bool> ChunkDocumentBatch(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var documentManager = scope.ServiceProvider.GetRequiredService<DocumentManager>();
        return await documentManager.ChunkDocumentBatch(stoppingToken);
    }

    protected virtual async Task<bool> GenerateEmbeddingBatch(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var documentManager = scope.ServiceProvider.GetRequiredService<DocumentManager>();
        return await documentManager.GenerateEmbeddingBatch(_embeddingCursor, stoppingToken);
    }
}
