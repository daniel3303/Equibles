using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.Data;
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

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Adversarial sibling to <see cref="DocumentScraperTests"/>, which only pins
/// the fiscal happy path (SEC returns a value / returns nothing). The
/// UpdateCompanyMetadata docstring is explicit: it is best-effort — a metadata
/// failure "is logged and reported but never blocks document scraping". So a
/// throwing GetCompanyMetadata must be isolated: the company is still
/// processed and the fault must NOT count as a scraping error (it is reported
/// out-of-band). If the catch were mis-scoped the exception would reach the
/// per-company catch and increment result.Errors.
/// </summary>
[Collection(CompanySyncThrottleCollection.Name)]
public class DocumentScraperUpdateCompanyMetadataErrorIsolationTests
{
    [Fact]
    public async Task ScrapeDocuments_GetCompanyMetadataThrows_IsolatedAndDoesNotCountAsError()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        var dbContext = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        dbContext.Database.EnsureCreated();
        EquityIssuer company = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "AAPL Inc",
            Cik: "0000320193"
        );
        dbContext.Set<EquityIssuer>().Add(company);
        dbContext.SaveChanges();

        var secEdgarClient = Substitute.For<ISecEdgarClient>();
        secEdgarClient
            .GetCompanyMetadata("0000320193")
            .Returns<CompanyMetadata>(_ => throw new HttpRequestException("SEC submissions down"));

        var services = new ServiceCollection();
        services.AddSingleton(dbContext);
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<CompanyFilingSyncStateRepository>();
        services.AddSingleton(Substitute.For<IBus>());
        services.AddScoped<EquityIdentityManager>();
        services.AddScoped<SecRegistrantProfileReader>();
        services.AddLogging();
        services.AddSingleton(secEdgarClient);
        services.AddSingleton(Substitute.For<IDocumentPersistenceService>());
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            scopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );

        var discovery = Substitute.For<IFilingDiscoveryService>();
        discovery
            .DiscoverCompaniesWithNewFilings(default, default)
            .ReturnsForAnyArgs(new List<EquityIssuer>());
        discovery
            .DiscoverCompaniesFromRecentFeed(default, default)
            .ReturnsForAnyArgs(new List<EquityIssuer>());

        DocumentScraper.ResetCompanySyncThrottleForTests();
        var scraper = new DocumentScraper(
            scopeFactory,
            Substitute.For<ICompanySyncService>(),
            discovery,
            [],
            Options.Create(
                new DocumentScraperOptions
                {
                    DocumentTypesToSync = [],
                }
            ),
            Options.Create(new WorkerOptions()),
            Substitute.For<ILogger<DocumentScraper>>(),
            errorReporter
        );

        var result = await scraper.ScrapeDocuments();

        // Best-effort contract: company still processed, fault NOT counted as a
        // scraping error, fiscal columns untouched.
        result.CompaniesProcessed.Should().Be(1);
        result.Errors.Should().Be(0);
        EquityIssuer persisted = await dbContext
            .Set<EquityIssuer>()
            .SingleAsync(c => c.Id == company.Id);
        persisted.FiscalYearEndMonth.Should().BeNull();
    }
}
