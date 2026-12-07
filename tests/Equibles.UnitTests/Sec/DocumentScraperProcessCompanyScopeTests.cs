using System.Reflection;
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
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins uncovered arms of <c>DocumentScraper.ProcessCompanyDocumentsWithScope</c>:
/// a document type with no SEC Edgar filter mapping (warn + continue), and the
/// per-company catch (a null DocumentTypesToSync makes the foreach throw, which
/// must be logged/reported as a company error rather than aborting the run), and
/// a company removed after the no-tracking target list was loaded.
/// </summary>
public class DocumentScraperProcessCompanyScopeTests
{
    private readonly ISecEdgarClient _secEdgarClient = Substitute.For<ISecEdgarClient>();
    private readonly IDocumentPersistenceService _persistence =
        Substitute.For<IDocumentPersistenceService>();

    private static EquiblesFinancialDbContext NewDbContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private DocumentScraper BuildScraper(
        EquiblesFinancialDbContext dbContext,
        DocumentScraperOptions options,
        EquityIssuerRepository companyRepository = null,
        IHostApplicationLifetime hostLifetime = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(dbContext);
        if (companyRepository == null)
            services.AddScoped<EquityIssuerRepository>();
        else
            services.AddSingleton(companyRepository);
        services.AddScoped<DocumentRepository>();
        services.AddScoped<ErrorRepository>();
        services.AddScoped<ErrorManager>();
        // DocumentScraper resolves CommonStockManager per scope to persist the
        // SEC-sourced fiscal year-end; IBus is an unrelated ctor
        // dep (SetCusip outbox event) the fiscal-year path never uses.
        services.AddSingleton(Substitute.For<IBus>());
        services.AddScoped<EquityIdentityManager>();
        services.AddScoped<SecRegistrantProfileReader>();
        services.AddLogging();
        services.AddSingleton(_secEdgarClient);
        services.AddSingleton(_persistence);
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        return new DocumentScraper(
            scopeFactory,
            Substitute.For<ICompanySyncService>(),
            Substitute.For<IFilingDiscoveryService>(),
            new List<IFilingProcessor>(),
            Options.Create(options),
            Options.Create(new WorkerOptions()),
            Substitute.For<ILogger<DocumentScraper>>(),
            new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>()),
            hostLifetime
        );
    }

    private static EquityIssuer SeedCompany(EquiblesFinancialDbContext db)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        db.Set<EquityIssuer>().Add(stock);
        db.SaveChanges();
        return stock;
    }

    private static async Task<bool> InvokeProcess(
        DocumentScraper scraper,
        EquityIssuer company,
        ScrapingResult result
    )
    {
        var m = typeof(DocumentScraper).GetMethod(
            "ProcessCompanyDocumentsWithScope",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        return await (Task<bool>)m.Invoke(scraper, [company, result]);
    }

    // An IPO registrant with no listing yet is read for its registration statements only, so no
    // periodic, current or ownership filing reaches a company without a listing.
    [Fact]
    public async Task ProcessCompanyDocumentsWithScope_FilerWithNoListing_ReadsOnlyRegistrationForms()
    {
        using var db = NewDbContext();
        var registrant = new EquityIssuer { Name = "Anthropic, PBC", Cik = "2130357" };
        db.Set<EquityIssuer>().Add(registrant);
        db.SaveChanges();
        _secEdgarClient
            .GetCompanyFilings(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>()
            )
            .Returns(new List<FilingData>());
        var scraper = BuildScraper(
            db,
            new DocumentScraperOptions
            {
                UseEventDrivenDiscovery = false,
                DocumentTypesToSync =
                [
                    DocumentType.TenK,
                    DocumentType.EightK,
                    DocumentType.FormFour,
                    DocumentType.SOne,
                    DocumentType.SOneA,
                    DocumentType.FinalProspectus,
                ],
            }
        );

        await InvokeProcess(scraper, registrant, new ScrapingResult());

        var readForms = _secEdgarClient
            .ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ISecEdgarClient.GetCompanyFilings))
            .Select(call => (string)call.GetArguments()[1])
            .ToList();
        readForms.Should().BeEquivalentTo(["S-1", "S-1/A", "424B4"]);
    }

    [Fact]
    public async Task ProcessCompanyDocumentsWithScope_DocumentTypeWithNoFilterMapping_WarnsAndSkips()
    {
        using var db = NewDbContext();
        EquityIssuer company = SeedCompany(db);
        // DocumentType.Other has no SEC Edgar filter mapping → the secFilter
        // == null branch logs a warning and continues, no error recorded.
        var scraper = BuildScraper(
            db,
            new DocumentScraperOptions
            {
                UseEventDrivenDiscovery = false,
                DocumentTypesToSync = [DocumentType.Other],
            }
        );
        var result = new ScrapingResult();

        await InvokeProcess(scraper, company, result);

        result.Errors.Should().Be(0, "an unmapped document type is skipped, not an error");
    }

    [Fact]
    public async Task ProcessCompanyDocumentsWithScope_LoopThrows_RecordsCompanyErrorAndContinues()
    {
        using var db = NewDbContext();
        EquityIssuer company = SeedCompany(db);
        // Null DocumentTypesToSync makes the foreach throw; the per-company
        // catch must convert that into a recorded error (company is loaded, so
        // the catch's company.Ticker access is safe) rather than propagating.
        var scraper = BuildScraper(
            db,
            new DocumentScraperOptions
            {
                UseEventDrivenDiscovery = false,
                DocumentTypesToSync = null,
            }
        );
        var result = new ScrapingResult();

        await InvokeProcess(scraper, company, result);

        result.Errors.Should().Be(1, "the loop failure is caught and recorded per company");
        result.ErrorMessages.Should().ContainSingle().Which.Should().Contain("AAPL");
    }

    [Fact]
    public async Task ProcessCompanyDocumentsWithScope_CompanyRemovedAfterTargetLoad_SkipsWithoutError()
    {
        using var db = NewDbContext();
        EquityIssuer company = SeedCompany(db);
        var scraper = BuildScraper(
            db,
            new DocumentScraperOptions
            {
                UseEventDrivenDiscovery = false,
                DocumentTypesToSync = [DocumentType.TenK],
            }
        );
        db.Remove(company.Presentation);
        db.RemoveRange(company.Securities.SelectMany(security => security.Listings));
        db.RemoveRange(company.Securities);
        db.Set<EquityIssuer>().Remove(company);
        db.SaveChanges();
        var result = new ScrapingResult();

        var processed = await InvokeProcess(scraper, company, result);

        processed.Should().BeFalse();
        result
            .Errors.Should()
            .Be(0, "a target deleted by the company sync is no longer actionable");
        await _secEdgarClient.DidNotReceiveWithAnyArgs().GetCompanyMetadata(default);
    }

    [Fact]
    public async Task ProcessCompanyDocumentsWithScope_CompanyLookupThrows_ReportsSnapshotIdentity()
    {
        using var db = NewDbContext();
        EquityIssuer company = SeedCompany(db);
        EquityIssuerRepository companyRepository = Substitute.For<EquityIssuerRepository>(db);
        companyRepository
            .Get(Arg.Any<object[]>())
            .Returns(
                Task.FromException<EquityIssuer>(new InvalidOperationException("lookup failed"))
            );
        var scraper = BuildScraper(
            db,
            new DocumentScraperOptions
            {
                UseEventDrivenDiscovery = false,
                DocumentTypesToSync = [DocumentType.TenK],
            },
            companyRepository
        );
        var result = new ScrapingResult();

        var processed = await InvokeProcess(scraper, company, result);

        processed.Should().BeFalse();
        result.Errors.Should().Be(1);
        result.ErrorMessages.Should().ContainSingle().Which.Should().Contain("AAPL");
        var error = db.Set<Error>().Should().ContainSingle().Subject;
        error.Context.Should().Be("DocumentScraper.ProcessCompany");
        error.RequestSummary.Should().Contain("ticker: AAPL").And.Contain(company.Id.ToString());
    }

    // A deploy stops the host mid-scrape: the company is neither stamped as synced nor
    // reported as failing, so it is read again after the restart.
    [Fact]
    public async Task ProcessCompanyDocumentsWithScope_HostStopsDuringFilingsRead_StopsWithoutProcessingOrError()
    {
        using var db = NewDbContext();
        EquityIssuer company = SeedCompany(db);
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        _secEdgarClient
            .GetCompanyFilings(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>()
            )
            .Returns(Task.FromCanceled<List<FilingData>>(stopping.Token));
        var scraper = BuildScraper(
            db,
            new DocumentScraperOptions
            {
                UseEventDrivenDiscovery = false,
                DocumentTypesToSync = [DocumentType.TenK],
            },
            hostLifetime: lifetime
        );
        var result = new ScrapingResult();

        var act = async () => await InvokeProcess(scraper, company, result);

        await act.Should().ThrowAsync<OperationCanceledException>();
        result.Errors.Should().Be(0);
        db.Set<Error>().Should().BeEmpty();
    }
}
