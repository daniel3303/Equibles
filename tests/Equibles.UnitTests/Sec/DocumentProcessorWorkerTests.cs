using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class DocumentProcessorWorkerTests
{
    [Fact]
    public void SleepInterval_IsFifteenSeconds()
    {
        var sut = new TestableDocumentProcessorWorker(
            Substitute.For<ILogger<DocumentProcessorWorker>>(),
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );

        sut.InvokeSleepInterval().Should().Be(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void ErrorSource_IsDocumentProcessor()
    {
        // DocumentProcessorWorker is the embedding worker that
        // sits downstream of SecScraperWorker. When BaseScraperWorker's catch-all reports
        // a failure, it tags the error with this enum value as the routing key for the
        // issue-tracker queue. The Sec.HostedService assembly hosts BOTH this worker
        // (`ErrorSource.DocumentProcessor`) and SecScraperWorker
        // (`ErrorSource.DocumentScraper`) — two intentionally distinct enum members
        // chosen so on-call can tell "the SEC website returned junk" (DocumentScraper)
        // from "Ollama choked while embedding a chunk" (DocumentProcessor). Those have
        // wildly different remediations: one points at SEC outages, the other at the
        // embedding stack. A regression that copy-pasted `DocumentScraper` here (the
        // two are visually similar; the source files even live in the same folder)
        // would silently merge the two operational queues — embedding failures would
        // start surfacing as "SEC scraper down" and trigger the wrong runbook. Pin the
        // literal value so the reorder is loud.
        var sut = new TestableDocumentProcessorWorker(
            Substitute.For<ILogger<DocumentProcessorWorker>>(),
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );

        sut.InvokeErrorSource().Should().Be(ErrorSource.DocumentProcessor);
    }

    [Fact]
    public void WorkerName_IsDocumentProcessor()
    {
        // Fifth WorkerName pin, completing the SleepInterval/ErrorSource/WorkerName
        // triple for DocumentProcessorWorker. WorkerName flows into BaseScraperWorker's
        // structured log scope and shows up in every Serilog line the worker emits —
        // it's the string on-call greps for in `data/worker/logs/log<date>.txt` when
        // chasing "is the embedding pipeline running?". DocumentProcessorWorker shares
        // the SEC worker assembly with SecScraperWorker ("SEC filing scraper") and
        // FtdScraperWorker ("FTD scraper") — three workers, three distinct names so a
        // tail -f can tell them apart at a glance. A copy-paste regression that gave
        // this worker "SEC filing scraper" would silently merge two operational
        // streams: the embedding pipeline's HTTP 429 churn against Ollama would start
        // appearing as filing-scraper noise, and runbook authors would point on-call
        // at the SEC website during what's actually an embedding-stack outage. Pin
        // the literal "Document processor" so the rename is loud, not silent.
        var sut = new TestableDocumentProcessorWorker(
            Substitute.For<ILogger<DocumentProcessorWorker>>(),
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );

        sut.InvokeWorkerName().Should().Be("Document processor");
    }

    [Fact]
    public async Task DoWork_WhenCycleGateIsFull_KeepsChunkingAcrossCyclesAndResumesEmbeddingOnceSlotOpens()
    {
        using var gate = new WorkerCycleGate(
            Options.Create(new WorkerCycleGateOptions { MaxConcurrentCycles = 1 })
        );
        var services = new ServiceCollection().AddSingleton(gate).BuildServiceProvider();
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        var sut = new TestableDocumentProcessorWorker(
            Substitute.For<ILogger<DocumentProcessorWorker>>(),
            scopeFactory,
            Substitute.For<ErrorReporter>(scopeFactory, Substitute.For<ILogger<ErrorReporter>>())
        );

        using var chunks = new TestChunkWorker(scopeFactory);
        var held = await gate.Acquire(CancellationToken.None);
        try
        {
            // The first chunk batch fails. Its retry and the next batch must run with the gate still full.
            await sut.InvokeDoWork(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            await sut.InvokeDoWork(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            await chunks.StartAsync(CancellationToken.None);
            await chunks.Drained.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await chunks.StopAsync(CancellationToken.None);
            chunks.Calls.Should().Be(3);
            chunks.Waits.First().Should().Be(TimeSpan.FromSeconds(15));
            sut.EmbedCalls.Should().Be(0);
            sut.ArchiveCalls.Should().Be(0);
        }
        finally
        {
            held.Dispose();
        }

        await sut.InvokeDoWork(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        sut.EmbedCalls.Should().Be(1);
        sut.ArchiveCalls.Should().Be(1);
    }

    private sealed class TestChunkWorker(IServiceScopeFactory scopes)
        : DocumentChunkWorker(
            Substitute.For<ILogger<DocumentChunkWorker>>(),
            scopes,
            new ErrorReporter(scopes, Substitute.For<ILogger<ErrorReporter>>())
        )
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Drained { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<bool> ChunkDocumentBatch(CancellationToken stoppingToken)
        {
            if (++Calls == 1)
                throw new InvalidOperationException("store unavailable");
            if (Calls == 3)
                Drained.TrySetResult();
            return Task.FromResult(Calls == 2);
        }

        public List<TimeSpan> Waits { get; } = [];

        protected override Task WaitForNextCycle(TimeSpan interval, CancellationToken stoppingToken)
        {
            Waits.Add(interval);
            return Calls == 1 ? Task.CompletedTask : Task.Delay(Timeout.Infinite, stoppingToken);
        }
    }

    private sealed class TestableDocumentProcessorWorker : DocumentProcessorWorker
    {
        public int EmbedCalls { get; private set; }
        public int ArchiveCalls { get; private set; }

        public TestableDocumentProcessorWorker(
            ILogger<DocumentProcessorWorker> logger,
            IServiceScopeFactory scopeFactory,
            ErrorReporter errorReporter
        )
            : base(logger, scopeFactory, errorReporter) { }

        public TimeSpan InvokeSleepInterval() => SleepInterval;

        public ErrorSource InvokeErrorSource() => ErrorSource;

        public string InvokeWorkerName() => WorkerName;

        public Task InvokeDoWork(CancellationToken stoppingToken) => DoWork(stoppingToken);

        protected override Task<bool> ProcessArchiveBatch(CancellationToken stoppingToken)
        {
            ArchiveCalls++;
            return Task.FromResult(false);
        }

        protected override Task<bool> GenerateEmbeddingBatch(CancellationToken stoppingToken)
        {
            EmbedCalls++;
            return Task.FromResult(false);
        }
    }
}
