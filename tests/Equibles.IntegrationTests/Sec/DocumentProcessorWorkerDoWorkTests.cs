using System.Reflection;
using Equibles.CommonStocks.Data.Models;
using Equibles.Errors.BusinessLogic;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class DocumentProcessorWorkerDoWorkTests : ParadeDbMcpTestBase
{
    public DocumentProcessorWorkerDoWorkTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task DoWork_NoPendingDocumentsAndEmbeddingsDisabled_EndsTheCycle()
    {
        var documentManager = new DocumentManager(
            new DocumentRepository(DbContext),
            new ChunkRepository(DbContext),
            new BackfillStateRepository(DbContext),
            Substitute.For<IDocumentProcessor>(),
            Options.Create(new EmbeddingConfig { Enabled = false }),
            Substitute.For<ILogger<DocumentManager>>()
        );

        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(DocumentManager), documentManager)
        );

        var worker = new DocumentProcessorWorker(
            Substitute.For<ILogger<DocumentProcessorWorker>>(),
            scopeFactory,
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );

        var doWork = typeof(DocumentProcessorWorker).GetMethod(
            "DoWork",
            BindingFlags.NonPublic | BindingFlags.Instance
        );

        // The archive is empty and embeddings are disabled.
        await (Task)doWork.Invoke(worker, [CancellationToken.None]);
    }

    [Fact]
    public async Task HostedWorkers_VectorCallBlocked_NewDocumentCommitsBeforeItReturns()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc."
        );
        var file = MakeFile();
        var chunked = MakeDocument(stock, file, DateTime.UtcNow.AddMinutes(-5));
        chunked.ChunkedAt = DateTime.UtcNow.AddMinutes(-4);
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<File>().Add(file);
        DbContext.Set<Document>().Add(chunked);
        DbContext
            .Set<Chunk>()
            .Add(
                new Chunk
                {
                    Id = Guid.NewGuid(),
                    DocumentId = chunked.Id,
                    Content = "needs embedding",
                    Index = 0,
                    StartPosition = 0,
                    EndPosition = 100,
                    StartLineNumber = 1,
                    DocumentType = chunked.DocumentType,
                    Ticker = "AAPL",
                    ReportingDate = chunked.ReportingDate.ToDateTime(
                        TimeOnly.MinValue,
                        DateTimeKind.Utc
                    ),
                    CreationTime = DateTime.UtcNow.AddMinutes(-4),
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => Fixture.CreateDbContext());
        services.AddScoped<DocumentRepository>();
        services.AddScoped<ChunkRepository>();
        services.AddScoped<BackfillStateRepository>();
        services.AddScoped<DocumentManager>();
        services.AddSingleton<ErrorReporter>();
        services.AddSingleton<DocumentProcessorWorker>();
        services.AddSingleton<DocumentChunkWorker>();
        services.Configure<EmbeddingConfig>(config =>
        {
            config.Enabled = true;
            config.BaseUrl = "http://example.test";
            config.ModelName = "fixture";
        });
        services.AddScoped<IDocumentProcessor>(scope =>
        {
            var processor = Substitute.For<IDocumentProcessor>();
            processor
                .GenerateEmbeddings(Arg.Any<List<Chunk>>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    started.TrySetResult();
                    return release.Task;
                });
            processor
                .ProcessDocument(Arg.Any<Document>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    call.Arg<Document>().ChunkedAt = DateTime.UtcNow;
                    await scope
                        .GetRequiredService<Equibles.Data.EquiblesFinancialDbContext>()
                        .SaveChangesAsync();
                });
            return processor;
        });
        await using var provider = services.BuildServiceProvider();
        var vectors = provider.GetRequiredService<DocumentProcessorWorker>();
        var chunks = provider.GetRequiredService<DocumentChunkWorker>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await vectors.StartAsync(timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            var arrivedFile = MakeFile();
            var arrived = MakeDocument(stock, arrivedFile, DateTime.UtcNow);
            DbContext.AddRange(arrivedFile, arrived);
            await DbContext.SaveChangesAsync(timeout.Token);

            await chunks.StartAsync(timeout.Token);
            // A separate connection must see the commit while the embedding request is still in flight.
            while (
                !await DbContext
                    .Set<Document>()
                    .AnyAsync(d => d.Id == arrived.Id && d.ChunkedAt != null, timeout.Token)
            )
                await Task.Delay(50, timeout.Token);
            release.Task.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
            await vectors.StopAsync(CancellationToken.None);
            await chunks.StopAsync(CancellationToken.None);
        }
    }

    private static File MakeFile() =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = "filing",
            Extension = "html",
            ContentType = "text/html",
            Size = 2,
            FileContent = new FileContent { Bytes = [0x01, 0x02] },
        };

    private static Document MakeDocument(EquityIssuer stock, File file, DateTime createdAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            ContentId = file.Id,
            DocumentType = DocumentType.TenK,
            ReportingDate = new DateOnly(2024, 3, 15),
            ReportingForDate = new DateOnly(2023, 12, 31),
            LineCount = 1,
            SourceUrl = "https://example.test/filing",
            CreationTime = createdAt,
        };
}
