#nullable enable

using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

[Collection(CompanySyncThrottleCollection.Name)]
public class SecCallerShutdownCancellationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task CompanySyncService_CancellationDuringListingAdmission_ForwardsTokenAndRethrowsWithoutError()
    {
        await using var db = CreateDb();
        var scopeFactory = CreateScopeFactory(db);
        using var stopping = new CancellationTokenSource();

        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.GetActiveCompanies().Returns(new List<CompanyInfo>());
        edgar
            .GetUnlistedTickerRegistrants()
            .Returns(
                new List<CompanyInfo>
                {
                    new()
                    {
                        Cik = "2130357",
                        Name = "Example Corp",
                        Tickers = ["EXMP"],
                    },
                }
            );
        edgar
            .GetCompanyFilings(
                "2130357",
                Arg.Any<string?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                stopping.Token
            )
            .Returns<Task<List<FilingData>>>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });

        var logger = Substitute.For<ILogger<CompanySyncService>>();
        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );
        var sut = new CompanySyncService(
            scopeFactory,
            edgar,
            Options.Create(new WorkerOptions()),
            logger,
            errorReporter,
            Substitute.For<IBus>()
        );

        var act = () => sut.SyncCompaniesFromSecApi(stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        errorScopeFactory.DidNotReceive().CreateScope();
        logger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task FilingItemsBackfillService_CancelledDuringGetCompanyFilings_RethrowsWithoutCountingFailure()
    {
        await using var db = CreateDb();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        db.Set<EquityIssuer>().Add(issuer);
        db.Set<Document>()
            .Add(
                new Document
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = issuer.Id,
                    Issuer = issuer,
                    DocumentType = DocumentType.EightK,
                    ReportingDate = new DateOnly(2025, 2, 1),
                    ReportingForDate = new DateOnly(2025, 2, 1),
                    AccessionNumber = "0000320193-25-000001",
                    Items = null,
                }
            );
        await db.SaveChangesAsync();

        using var stopping = new CancellationTokenSource();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings(
                "0000320193",
                Arg.Any<string?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                stopping.Token
            )
            .Returns<Task<List<FilingData>>>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });

        var sut = new FilingItemsBackfillService(
            new DocumentRepository(db),
            edgar,
            NullLogger<FilingItemsBackfillService>.Instance
        );

        var act = () => sut.Backfill(10, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await edgar
            .Received(1)
            .GetCompanyFilings(
                "0000320193",
                Arg.Any<string?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                stopping.Token
            );
    }

    [Fact]
    public async Task SecRegistrantProfileReader_CancelledDuringArchiveHistory_RethrowsWithoutPersisting()
    {
        await using var db = CreateDb();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BDC1",
            Name: "BDC Example",
            Cik: "0000999999"
        );
        db.Set<EquityIssuer>().Add(issuer);
        await db.SaveChangesAsync();

        using var stopping = new CancellationTokenSource();
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings(
                "0000999999",
                Arg.Any<string?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                stopping.Token
            )
            .Returns<Task<List<FilingData>>>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });

        var reader = new SecRegistrantProfileReader(
            edgar,
            new EquityIdentityManager(new EquityIssuerRepository(db), Substitute.For<IBus>()),
            NullLogger<SecRegistrantProfileReader>.Instance
        );
        var metadata = new CompanyMetadata
        {
            Cik = "0000999999",
            Sic = "",
            HasArchivedFilings = true,
            StateOfIncorporation = "DE",
        };

        var act = () => reader.Store(issuer, metadata, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        issuer.SecRegistrantProfileReadOn.Should().BeNull();
    }

    [Fact]
    public async Task DocumentScraper_CallerCancelledDuringCompanySyncWithoutHostLifetime_RethrowsWithoutReporting()
    {
        DocumentScraper.ResetCompanySyncThrottleForTests();
        using var stopping = new CancellationTokenSource();
        var companySync = Substitute.For<ICompanySyncService>();
        companySync
            .SyncCompaniesFromSecApi(stopping.Token)
            .Returns<Task>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });
        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );
        var logger = Substitute.For<ILogger<DocumentScraper>>();
        var sut = new DocumentScraper(
            Substitute.For<IServiceScopeFactory>(),
            companySync,
            Substitute.For<IFilingDiscoveryService>(),
            Enumerable.Empty<IFilingProcessor>(),
            Options.Create(new DocumentScraperOptions()),
            Options.Create(new WorkerOptions()),
            logger,
            errorReporter
        );

        try
        {
            var act = () => sut.ScrapeDocuments(stopping.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            errorScopeFactory.DidNotReceive().CreateScope();
            logger
                .DidNotReceive()
                .Log(
                    LogLevel.Error,
                    Arg.Any<EventId>(),
                    Arg.Any<object>(),
                    Arg.Any<Exception?>(),
                    Arg.Any<Func<object, Exception?, string>>()
                );
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }
    }

    [Fact]
    public async Task DocumentScraper_CreateDocumentCancelledViaWorkerLaneStoppingToken_DoesNotRetryOrLogError()
    {
        var dbName = Guid.NewGuid().ToString();
        var dbRoot = new InMemoryDatabaseRoot();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        issuer.FiscalYearEndMonth = 9;
        issuer.FiscalYearEndDay = 30;
        await using (var seed = CreateDb(dbName, dbRoot))
        {
            seed.Set<EquityIssuer>().Add(issuer);
            await seed.SaveChangesAsync();
        }

        using var hostStopping = new CancellationTokenSource();
        using var workerStopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(hostStopping.Token);

        var filing = new FilingData
        {
            Cik = "0000320193",
            AccessionNumber = "0000320193-25-000001",
            FilingDate = new DateOnly(2025, 1, 15),
            ReportDate = new DateOnly(2024, 12, 31),
            Form = "10-K",
        };
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar
            .GetCompanyFilings(
                "0000320193",
                "10-K",
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns([filing]);
        edgar
            .GetDocumentContent(Arg.Any<FilingData>())
            .Returns<Task<string>>(_ =>
            {
                workerStopping.Cancel();
                throw new OperationCanceledException(workerStopping.Token);
            });

        var persistence = Substitute.For<IDocumentPersistenceService>();
        persistence
            .GetKnownFilingKeys(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<IReadOnlyCollection<string>>()
            )
            .Returns((new HashSet<string>(), new HashSet<(DateOnly, DateOnly)>()));

        var services = new ServiceCollection();
        services.AddScoped(_ => CreateDb(dbName, dbRoot));
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<FailedFilingIngestRepository>();
        services.AddScoped<CompanyFilingSyncStateRepository>();
        services.AddScoped(_ => new EquityIdentityManager(
            new EquityIssuerRepository(CreateDb(dbName, dbRoot)),
            Substitute.For<IBus>()
        ));
        services.AddSingleton(edgar);
        services.AddSingleton(persistence);
        services.AddSingleton(Substitute.For<ISecDocumentHtmlNormalizer>());
        services.AddSingleton(Substitute.For<ISecDocumentHtmlToMarkdownConverter>());
        services.AddSingleton(Substitute.For<IPdfTextExtractor>());
        services.AddSingleton<ILogger<SecRegistrantProfileReader>>(
            NullLogger<SecRegistrantProfileReader>.Instance
        );
        services.AddScoped<SecRegistrantProfileReader>();

        await using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );
        var logger = Substitute.For<ILogger<DocumentScraper>>();
        var discovery = Substitute.For<IFilingDiscoveryService>();
        discovery
            .DiscoverCompaniesWithNewFilings(default, default)
            .ReturnsForAnyArgs(new List<EquityIssuer>());
        discovery
            .DiscoverCompaniesFromRecentFeed(default, default)
            .ReturnsForAnyArgs(new List<EquityIssuer>());
        DocumentScraper.ResetCompanySyncThrottleForTests();
        var sut = new DocumentScraper(
            scopeFactory,
            Substitute.For<ICompanySyncService>(),
            discovery,
            Enumerable.Empty<IFilingProcessor>(),
            Options.Create(
                new DocumentScraperOptions
                {
                    DocumentTypesToSync = [DocumentType.TenK],
                }
            ),
            Options.Create(new WorkerOptions()),
            logger,
            errorReporter,
            hostLifetime: lifetime
        );

        try
        {
            var act = async () =>
            {
                using var _ = WorkerLane.Enter(
                    typeof(SecCallerShutdownCancellationTests),
                    workerStopping.Token
                );
                await sut.ScrapeDocuments(CancellationToken.None);
            };

            await act.Should().ThrowAsync<OperationCanceledException>();
            hostStopping.IsCancellationRequested.Should().BeFalse();
            await edgar.Received(1).GetDocumentContent(Arg.Any<FilingData>());
            errorScopeFactory.DidNotReceive().CreateScope();
            logger
                .DidNotReceive()
                .Log(
                    LogLevel.Error,
                    Arg.Any<EventId>(),
                    Arg.Any<object>(),
                    Arg.Any<Exception?>(),
                    Arg.Any<Func<object, Exception?, string>>()
                );
            await using var verify = CreateDb(dbName, dbRoot);
            verify.Set<CompanyFilingSyncState>().Should().BeEmpty();
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }
    }

    [Fact]
    public async Task FundSeriesRefreshWorker_HostApplicationStoppingCancelled_StopsCleanlyAndLinksWorkerLane()
    {
        using var hostStopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(hostStopping.Token);

        var entered = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var refreshService = Substitute.For<FundSeriesRefreshService>(
            Substitute.For<IServiceScopeFactory>(),
            NullLogger<FundSeriesRefreshService>.Instance
        );
        refreshService
            .RebuildAllAsync(Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var token = callInfo.Arg<CancellationToken>();
                WorkerLane.StoppingToken.Should().Be(token);
                entered.TrySetResult(token);
                await Task.Delay(Timeout.Infinite, token);
            });

        using var worker = new ImmediateFundSeriesRefreshWorker(refreshService, lifetime);

        await worker.StartAsync(CancellationToken.None);
        var workerToken = await entered.Task.WaitAsync(Deadline);

        await hostStopping.CancelAsync();
        await worker.ExecuteTask!.WaitAsync(Deadline);
        await worker.StopAsync(CancellationToken.None);

        workerToken.IsCancellationRequested.Should().BeTrue();
        worker.ExecuteTask.IsCompletedSuccessfully.Should().BeTrue();
    }

    private static EquiblesFinancialDbContext CreateDb(
        string? name = null,
        InMemoryDatabaseRoot? root = null
    )
    {
        var builder = new DbContextOptionsBuilder<EquiblesFinancialDbContext>();
        if (root != null)
            builder.UseInMemoryDatabase(name ?? Guid.NewGuid().ToString(), root);
        else
            builder.UseInMemoryDatabase(name ?? Guid.NewGuid().ToString());
        var options = builder.EnableServiceProviderCaching(false).Options;
        var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
                // Company sync refreshes registration evidence before it reaches listing admission.
                new FinancialFactsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    private static IServiceScopeFactory CreateScopeFactory(EquiblesFinancialDbContext db)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(EquiblesFinancialDbContext)).Returns(db);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var factory = Substitute.For<IServiceScopeFactory>();
        factory.CreateScope().Returns(scope);
        return factory;
    }

    private sealed class ImmediateFundSeriesRefreshWorker(
        FundSeriesRefreshService refreshService,
        IHostApplicationLifetime hostLifetime
    )
        : FundSeriesRefreshWorker(
            refreshService,
            NullLogger<FundSeriesRefreshWorker>.Instance,
            hostLifetime
        )
    {
        protected override TimeSpan StartupDelay => TimeSpan.Zero;
    }
}
