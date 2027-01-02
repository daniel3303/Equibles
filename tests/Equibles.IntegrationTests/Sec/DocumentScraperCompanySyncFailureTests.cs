using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// A failed company-directory sync is reported as DocumentScraper.SyncCompanies and
/// the cycle still discovers filings against the stored directory. A discovery
/// failure still lands on the scrape's outer catch. A shutdown cancellation during
/// the sync is not an error.
/// </summary>
[Collection(CompanySyncThrottleCollection.Name)]
public class DocumentScraperCompanySyncFailureTests
{
    [Fact]
    public async Task ScrapeDocuments_CompanySyncThrows_RecordsErrorAndStillDiscoversFilings()
    {
        DocumentScraper.ResetCompanySyncThrottleForTests();
        await using var harness = Harness.Create();
        harness
            .CompanySync.SyncCompaniesFromSecApi(Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new HttpRequestException("SEC EDGAR 503"));

        try
        {
            var result = await harness.Scraper.ScrapeDocuments(CancellationToken.None);

            result.Errors.Should().Be(1);
            result.ErrorMessages.Should().ContainSingle().Which.Should().Contain("SEC EDGAR 503");
            var error = harness.Db.Set<Error>().Should().ContainSingle().Subject;
            error.Context.Should().Be("DocumentScraper.SyncCompanies");
            error.Message.Should().Contain("503");
            harness
                .Db.Set<Error>()
                .Should()
                .NotContain(e => e.Context == "DocumentScraper.ScrapeDocuments");
            await harness
                .Discovery.ReceivedWithAnyArgs(1)
                .DiscoverCompaniesWithNewFilings(default, default);
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }
    }

    [Fact]
    public async Task ScrapeDocuments_DiscoveryThrows_RecordsScrapeDocumentsError()
    {
        DocumentScraper.ResetCompanySyncThrottleForTests();
        await using var harness = Harness.Create();
        harness
            .Discovery.DiscoverCompaniesWithNewFilings(default, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("discovery failed"));

        try
        {
            var result = await harness.Scraper.ScrapeDocuments(CancellationToken.None);

            result.Errors.Should().Be(1);
            var error = harness.Db.Set<Error>().Should().ContainSingle().Subject;
            error.Context.Should().Be("DocumentScraper.ScrapeDocuments");
            error.Message.Should().Contain("discovery failed");
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }
    }

    [Fact]
    public async Task ScrapeDocuments_CompanySyncCancelledOnShutdown_RethrowsWithoutReportingError()
    {
        DocumentScraper.ResetCompanySyncThrottleForTests();
        using var stopping = new CancellationTokenSource();
        await using var harness = Harness.Create();
        harness
            .CompanySync.SyncCompaniesFromSecApi(stopping.Token)
            .Returns<Task>(_ =>
            {
                stopping.Cancel();
                throw new OperationCanceledException(stopping.Token);
            });

        try
        {
            var act = () => harness.Scraper.ScrapeDocuments(stopping.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            harness.Db.Set<Error>().Should().BeEmpty();
            harness
                .Logger.DidNotReceive()
                .Log(
                    LogLevel.Error,
                    Arg.Any<EventId>(),
                    Arg.Any<object>(),
                    Arg.Any<Exception>(),
                    Arg.Any<Func<object, Exception, string>>()
                );
        }
        finally
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
        }
    }

    private sealed class FilingSyncModuleConfiguration : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Entity<CompanyFilingSyncState>();
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public EquiblesFinancialDbContext Db { get; }
        public ICompanySyncService CompanySync { get; }
        public IFilingDiscoveryService Discovery { get; }
        public ILogger<DocumentScraper> Logger { get; }
        public DocumentScraper Scraper { get; }
        private readonly ServiceProvider _provider;

        private Harness(
            EquiblesFinancialDbContext db,
            ICompanySyncService companySync,
            IFilingDiscoveryService discovery,
            ILogger<DocumentScraper> logger,
            DocumentScraper scraper,
            ServiceProvider provider
        )
        {
            Db = db;
            CompanySync = companySync;
            Discovery = discovery;
            Logger = logger;
            Scraper = scraper;
            _provider = provider;
        }

        public static Harness Create()
        {
            var db = TestDbContextFactory.Create(
                new CommonStocksModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new FilingSyncModuleConfiguration(),
                new MediaModuleConfiguration()
            );

            var companySync = Substitute.For<ICompanySyncService>();
            var discovery = Substitute.For<IFilingDiscoveryService>();
            discovery
                .DiscoverCompaniesWithNewFilings(default, default)
                .ReturnsForAnyArgs(new List<EquityIssuer>());
            discovery
                .DiscoverCompaniesFromRecentFeed(default, default)
                .ReturnsForAnyArgs(new List<EquityIssuer>());

            var services = new ServiceCollection();
            services.AddSingleton(db);
            services.AddScoped<EquityIssuerRepository>();
            services.AddScoped<CompanyFilingSyncStateRepository>();
            services.AddScoped<ErrorRepository>();
            services.AddScoped<ErrorManager>();
            services.AddSingleton(Substitute.For<IBus>());
            services.AddScoped<EquityIdentityManager>();
            services.AddLogging();
            var provider = services.BuildServiceProvider();
            var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
            var logger = Substitute.For<ILogger<DocumentScraper>>();
            var scraper = new DocumentScraper(
                scopeFactory,
                companySync,
                discovery,
                Enumerable.Empty<IFilingProcessor>(),
                Options.Create(new DocumentScraperOptions { DocumentTypesToSync = [] }),
                Options.Create(new WorkerOptions()),
                logger,
                new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>())
            );

            return new Harness(db, companySync, discovery, logger, scraper, provider);
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await Db.DisposeAsync();
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CompanySyncThrottleCollection
{
    public const string Name = "Company sync throttle";
}
