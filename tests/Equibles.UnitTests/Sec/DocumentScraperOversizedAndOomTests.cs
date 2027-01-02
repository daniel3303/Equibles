using System.Reflection;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Media.Data;
using Equibles.Sec.BusinessLogic;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Polly;

namespace Equibles.UnitTests.Sec;

public class DocumentScraperOversizedAndOomTests
{
    private const string Accession = "0000320193-25-000001";
    private const string LaterAccession = "0000320193-25-000002";

    private sealed class TombstoneOnlyModuleConfiguration : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Entity<FailedFilingIngest>();
        }
    }

    [Fact]
    public async Task BuildRetryPipeline_SecResponseTooLarge_IsNotRetried()
    {
        var scraper = BareScraper();
        var pipeline = RetryPipeline(scraper);
        var attempts = 0;

        var act = () =>
            pipeline
                .ExecuteAsync(_ =>
                {
                    attempts++;
                    throw new SecResponseTooLargeException("https://www.sec.gov/x", 256);
                })
                .AsTask();

        await act.Should().ThrowAsync<SecResponseTooLargeException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task BuildRetryPipeline_OutOfMemory_IsNotRetried()
    {
        var scraper = BareScraper();
        var pipeline = RetryPipeline(scraper);
        var attempts = 0;

        var act = () =>
            pipeline
                .ExecuteAsync(_ =>
                {
                    attempts++;
                    throw new InvalidOperationException("query failed", new OutOfMemoryException());
                })
                .AsTask();

        await act.Should().ThrowAsync<InvalidOperationException>();
        attempts.Should().Be(1);
    }

    [Fact]
    public async Task OversizedFiling_IsTombstoned_DoesNotMarkDepartedPassUnread_AndNextCycleSkips()
    {
        await using var ctx = await SeedCompany(CreateContext());
        var persistence = MissingPersistence();
        var secEdgar = EdgarWithFilings(Filing(Accession));
        var tooLarge = new SecResponseTooLargeException(
            "https://www.sec.gov/Archives/edgar/data/320193/000032019325000001/0000320193-25-000001.txt",
            256L * 1024 * 1024
        );
        secEdgar.GetDocumentContent(Arg.Any<FilingData>()).Returns<string>(_ => throw tooLarge);
        var scraper = BuildScraper(ctx, secEdgar, persistence);
        var departed = new DepartedFilerPass(new DateOnly(2026, 1, 1));
        SetDepartedPass(scraper, departed);

        var first = await scraper.ScrapeDocuments();

        first.Errors.Should().Be(1);
        departed.Unread.Should().BeFalse();
        await secEdgar.Received(1).GetDocumentContent(Arg.Any<FilingData>());
        var tombstone = await ctx.Set<FailedFilingIngest>().SingleAsync();
        tombstone.AccessionNumber.Should().Be(Accession);
        tombstone.AttemptCount.Should().Be(1);
        tombstone.NextRetryAt.Should().BeAfter(DateTime.UtcNow);

        var second = await scraper.ScrapeDocuments();

        second.DocumentsSkipped.Should().Be(1);
        await secEdgar.Received(1).GetDocumentContent(Arg.Any<FilingData>());
        (await ctx.Set<FailedFilingIngest>().SingleAsync()).AttemptCount.Should().Be(1);
    }

    [Fact]
    public async Task OutOfMemory_EndsTheCycleWithoutBurningTheRemainingFiling()
    {
        await using var ctx = await SeedCompany(CreateContext());
        var persistence = MissingPersistence();
        var secEdgar = EdgarWithFilings(Filing(Accession), Filing(LaterAccession));
        secEdgar
            .GetDocumentContent(Arg.Is<FilingData>(f => f.AccessionNumber == Accession))
            .Returns<string>(_ => throw new OutOfMemoryException());
        secEdgar
            .GetDocumentContent(Arg.Is<FilingData>(f => f.AccessionNumber == LaterAccession))
            .Returns("<html>later</html>");
        var scraper = BuildScraper(ctx, secEdgar, persistence);

        var act = () => scraper.ScrapeDocuments();

        await act.Should().ThrowAsync<OutOfMemoryException>();
        await secEdgar
            .Received(1)
            .GetDocumentContent(Arg.Is<FilingData>(f => f.AccessionNumber == Accession));
        await secEdgar
            .DidNotReceive()
            .GetDocumentContent(Arg.Is<FilingData>(f => f.AccessionNumber == LaterAccession));
    }

    private static DocumentScraper BareScraper() =>
        new(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ICompanySyncService>(),
            Substitute.For<IFilingDiscoveryService>(),
            new List<IFilingProcessor>(),
            Options.Create(new DocumentScraperOptions()),
            Options.Create(new WorkerOptions()),
            Substitute.For<ILogger<DocumentScraper>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );

    private static ResiliencePipeline RetryPipeline(DocumentScraper scraper) =>
        (ResiliencePipeline)
            typeof(DocumentScraper)
                .GetMethod("BuildRetryPipeline", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(scraper, [])!;

    private static void SetDepartedPass(DocumentScraper scraper, DepartedFilerPass pass) =>
        typeof(DocumentScraper)
            .GetField("_departedPass", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(scraper, pass);

    private static EquiblesFinancialDbContext CreateContext() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .EnableServiceProviderCaching(false)
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
                new MediaModuleConfiguration(),
                new TombstoneOnlyModuleConfiguration(),
            }
        );

    private static async Task<EquiblesFinancialDbContext> SeedCompany(
        EquiblesFinancialDbContext ctx
    )
    {
        ctx.Database.EnsureCreated();
        ctx.Set<EquityIssuer>()
            .Add(
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Id: Guid.NewGuid(),
                    Ticker: "AAPL",
                    Name: "Apple Inc.",
                    Cik: "0000320193"
                )
            );
        await ctx.SaveChangesAsync();
        return ctx;
    }

    private static FilingData Filing(string accession) =>
        new()
        {
            Cik = "0000320193",
            AccessionNumber = accession,
            FilingDate = new DateOnly(2025, 1, 15),
            ReportDate = new DateOnly(2024, 12, 31),
            Form = "10-K",
        };

    private static ISecEdgarClient EdgarWithFilings(params FilingData[] filings)
    {
        var secEdgar = Substitute.For<ISecEdgarClient>();
        secEdgar
            .GetCompanyFilings(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateOnly?>())
            .Returns(filings.ToList());
        return secEdgar;
    }

    private static IDocumentPersistenceService MissingPersistence()
    {
        var persistence = Substitute.For<IDocumentPersistenceService>();
        persistence
            .Exists(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<DateOnly>(),
                Arg.Any<DateOnly>(),
                Arg.Any<string>()
            )
            .Returns(false);
        persistence
            .GetKnownFilingKeys(
                Arg.Any<EquityIssuer>(),
                Arg.Any<DocumentType>(),
                Arg.Any<IReadOnlyCollection<string>>()
            )
            .Returns(([], new HashSet<(DateOnly FilingDate, DateOnly ReportDate)>()));
        return persistence;
    }

    private static DocumentScraper BuildScraper(
        EquiblesFinancialDbContext ctx,
        ISecEdgarClient secEdgar,
        IDocumentPersistenceService persistence
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(ctx);
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<DocumentRepository>();
        services.AddScoped<FailedFilingIngestRepository>();
        services.AddSingleton(Substitute.For<IBus>());
        services.AddScoped<EquityIdentityManager>();
        services.AddScoped<SecRegistrantProfileReader>();
        services.AddSingleton(secEdgar);
        services.AddSingleton(persistence);
        services.AddSingleton(Substitute.For<ISecDocumentHtmlNormalizer>());
        services.AddSingleton(Substitute.For<ISecDocumentHtmlToMarkdownConverter>());
        services.AddSingleton(Substitute.For<IPdfTextExtractor>());
        services.AddLogging();
        services.AddSingleton<IOptions<XbrlCaptureOptions>>(
            Options.Create(new XbrlCaptureOptions())
        );
        services.AddScoped<XbrlEnvelopeCaptureService>();
        services.AddSingleton<IOptions<AsFiledHtmlCaptureOptions>>(
            Options.Create(new AsFiledHtmlCaptureOptions())
        );
        services.AddScoped<AsFiledHtmlCaptureService>();
        var scopeFactory = services
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

        return new DocumentScraper(
            scopeFactory,
            Substitute.For<ICompanySyncService>(),
            Substitute.For<IFilingDiscoveryService>(),
            new List<IFilingProcessor>(),
            Options.Create(
                new DocumentScraperOptions
                {
                    UseEventDrivenDiscovery = false,
                    DocumentTypesToSync = [DocumentType.TenK],
                }
            ),
            Options.Create(new WorkerOptions()),
            Substitute.For<ILogger<DocumentScraper>>(),
            new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>())
        );
    }
}
