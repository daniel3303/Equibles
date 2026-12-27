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

    // A model reload can fault every batch for a minute or two. With backoff capped at 15 seconds,
    // twenty consecutive failures report a sustained outage after about five minutes.
    protected override int ErrorReportThreshold => 20;

    // Each batch uses a fresh scope. Keep both walks alive between batches on the singleton.
    private readonly BackfillCursor _embeddingCursor = new(DocumentManager.EmbeddingCursorName);
    private readonly BackfillCursor _archiveEmbeddingCursor = new("archive-chunk-embedding");

    public DocumentProcessorWorker(
        ILogger<DocumentProcessorWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter
    )
        : base(logger, scopeFactory, errorReporter) { }

    // Return the permit and check for live embeddings between archive batches and scan ranges.
    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested && TryAcquireCycleGate(out var permit))
        {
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

    protected virtual async Task<bool> ProcessArchiveBatch(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<DocumentManager>();
        return await manager.ProcessArchiveBatch(_archiveEmbeddingCursor, stoppingToken);
    }

    protected virtual async Task<bool> GenerateEmbeddingBatch(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var documentManager = scope.ServiceProvider.GetRequiredService<DocumentManager>();
        return await documentManager.GenerateEmbeddingBatch(_embeddingCursor, stoppingToken);
    }
}
