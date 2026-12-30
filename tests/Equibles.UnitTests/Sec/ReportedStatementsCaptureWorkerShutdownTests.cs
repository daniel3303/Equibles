#nullable enable

using System.Net;
using Equibles.CommonStocks.Data;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class ReportedStatementsCaptureWorkerShutdownTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ExecuteAsync_HostStopsMidSecFetch_LeavesCaptureAttemptsUnchangedAndReportsNoError()
    {
        var dbName = Guid.NewGuid().ToString();
        var dbRoot = new InMemoryDatabaseRoot();
        var documentId = Guid.NewGuid();
        await using (var seed = CreateDb(dbName, dbRoot))
        {
            seed.Set<Document>()
                .Add(
                    new Document
                    {
                        Id = documentId,
                        DocumentType = DocumentType.TenK,
                        ReportingDate = new DateOnly(2025, 10, 31),
                        ReportingForDate = new DateOnly(2025, 9, 27),
                        AccessionNumber = "0000320193-25-000001",
                        SourceUrl =
                            "https://www.sec.gov/Archives/edgar/data/320193/0000320193-25-000001.txt",
                        XbrlStatus = XbrlCaptureStatus.Captured,
                        ReportedStatementsStatus = XbrlCaptureStatus.NotChecked,
                        ReportedStatementsCaptureAttempts = 0,
                    }
                );
            await seed.SaveChangesAsync();
        }

        using var hostStopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(hostStopping.Token);

        var requestStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["Sec:ContactEmail"] = "test@example.com" }
            )
            .Build();
        var edgar = new SecEdgarClient(
            new RateLimiter(100, TimeSpan.FromSeconds(1)),
            new HttpClient(new BlockingHandler(requestStarted)),
            NullLogger<SecEdgarClient>.Instance,
            config,
            hostLifetime: lifetime
        );

        var services = new ServiceCollection();
        services.AddSingleton(lifetime);
        services.AddScoped(_ => CreateDb(dbName, dbRoot));
        services.AddScoped<DocumentRepository>();
        services.AddSingleton<ISecEdgarClient>(edgar);
        services.AddSingleton(Substitute.For<IFileManager>());
        services.AddSingleton<ILogger<ReportedStatementsCaptureService>>(
            NullLogger<ReportedStatementsCaptureService>.Instance
        );
        services.AddScoped<ReportedStatementsCaptureService>();

        await using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var logger = Substitute.For<ILogger<ReportedStatementsCaptureWorker>>();
        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );

        using var worker = new ImmediateReportedStatementsCaptureWorker(
            logger,
            scopeFactory,
            errorReporter,
            Options.Create(new ReportedStatementsCaptureOptions { BatchSize = 5 }),
            config
        );

        await worker.StartAsync(CancellationToken.None);
        await requestStarted.Task.WaitAsync(Deadline);

        await hostStopping.CancelAsync();
        await worker.ExecuteTask!.WaitAsync(Deadline);
        await worker.StopAsync(CancellationToken.None);

        worker.ExecuteTask.IsCompletedSuccessfully.Should().BeTrue();
        await using var verify = CreateDb(dbName, dbRoot);
        var stored = await verify.Set<Document>().SingleAsync(d => d.Id == documentId);
        stored.ReportedStatementsCaptureAttempts.Should().Be(0);
        stored.ReportedStatementsStatus.Should().Be(XbrlCaptureStatus.NotChecked);
        errorScopeFactory.DidNotReceive().CreateScope();
        logger
            .DidNotReceive()
            .Log(
                LogLevel.Warning,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private static EquiblesFinancialDbContext CreateDb(string name, InMemoryDatabaseRoot root)
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(name, root)
            .EnableServiceProviderCaching(false)
            .Options;
        var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    private sealed class ImmediateReportedStatementsCaptureWorker(
        ILogger<ReportedStatementsCaptureWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<ReportedStatementsCaptureOptions> options,
        IConfiguration configuration
    ) : ReportedStatementsCaptureWorker(logger, scopeFactory, errorReporter, options, configuration)
    {
        protected override TimeSpan StartupDelay => TimeSpan.Zero;
        protected override bool SkipStartupCycleWhenFresh => false;
        protected override bool PacedOnStartup => false;
    }

    private sealed class BlockingHandler(TaskCompletionSource requestStarted) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            requestStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
