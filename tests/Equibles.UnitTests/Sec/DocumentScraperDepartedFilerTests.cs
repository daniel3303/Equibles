using System.Net;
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
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Equibles.UnitTests.Sec;

// A departed filer (its presentation listing no longer trades) that was never enumerated gets one
// history pass through the scraper's own per-company path, bounded by its delisting date, without
// writing its company record.
[Collection(CompanySyncThrottleCollection.Name)]
public class DocumentScraperDepartedFilerTests
{
    private const string DepartedCik = "0000111111";
    private static readonly DateOnly DelistedOn = new(2024, 6, 28);
    private static readonly DateOnly FiledThrough = DelistedOn.AddDays(90);

    [Fact]
    public void SelectDepartedFilers_MostRecentlyDelistedFirst_CappedAndBoundedByGraceDays()
    {
        var older = new DepartedFilerCandidate(Guid.NewGuid(), new DateOnly(2022, 3, 1));
        var newest = new DepartedFilerCandidate(Guid.NewGuid(), new DateOnly(2025, 9, 30));
        var middle = new DepartedFilerCandidate(Guid.NewGuid(), new DateOnly(2023, 11, 15));

        var selection = DocumentScraper.SelectDepartedFilers(
            [older, newest, middle],
            new DateOnly(2020, 1, 1),
            graceDays: 90,
            maxFilers: 2
        );

        selection
            .Selected.Should()
            .Equal(
                new DepartedFilerTarget(newest.IssuerId, new DateOnly(2025, 12, 29)),
                new DepartedFilerTarget(middle.IssuerId, new DateOnly(2024, 2, 13))
            );
        selection.Waiting.Should().Be(3);
    }

    // No delisting date means no bound for the read, so the filer is skipped and counted, never
    // given an invented date; a bound before the sync floor leaves nothing to read.
    [Fact]
    public void SelectDepartedFilers_UndatedOrDelistedBeforeTheFloor_SkippedAndCounted()
    {
        var undated = new DepartedFilerCandidate(Guid.NewGuid(), null);
        var beforeFloor = new DepartedFilerCandidate(Guid.NewGuid(), new DateOnly(2019, 9, 1));
        var withinGrace = new DepartedFilerCandidate(Guid.NewGuid(), new DateOnly(2019, 11, 1));

        var selection = DocumentScraper.SelectDepartedFilers(
            [undated, beforeFloor, withinGrace],
            new DateOnly(2020, 1, 1),
            graceDays: 90,
            maxFilers: 10
        );

        selection.Selected.Select(target => target.IssuerId).Should().Equal(withinGrace.IssuerId);
        selection.Undated.Should().Be(1);
        selection.BeforeFloor.Should().Be(1);
    }

    // The in-memory provider runs any LINQ shape; this pins the selection on PostgreSQL's.
    [Fact]
    public void NeverEnumeratedDepartedFilers_TranslatesToOneQueryExcludingStampedFilers()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseNpgsql("Host=localhost;Database=translation-only")
            .Options;
        using var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new DocumentOnlyModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );

        var sql = DocumentScraper
            .NeverEnumeratedDepartedFilers(
                new EquityIssuerRepository(db),
                new CompanyFilingSyncStateRepository(db)
            )
            .ToQueryString();

        sql.Should().Contain("NOT IN (");
        sql.Should().Contain("\"CompanyFilingSyncState\"");
        sql.Should().Contain("\"DelistedOn\"");
    }

    [Fact]
    public async Task ScrapeDocuments_DepartedFiler_StoresItsFilingsThroughTheBoundAndStampsIt()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(DepartedCik, Filing(DepartedCik, "0000111111-24-000001"));

        await harness.Scrape();

        await harness
            .SecEdgarClient.Received(1)
            .GetCompanyFilings(DepartedCik, "10-K", new DateOnly(2020, 1, 1), FiledThrough);
        harness.SavedAccessions().Should().Equal("0000111111-24-000001");
        harness.IsStamped(departed.Id).Should().BeTrue();
    }

    // After a merger EDGAR's record for the CIK can describe the acquirer, so nothing it states
    // reaches the departed filer's company record.
    [Fact]
    public async Task ScrapeDocuments_DepartedFiler_LeavesItsCompanyRecordUntouched()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(
            DepartedCik,
            Filing(DepartedCik, "0000111111-24-000001"),
            new CompanyMetadata
            {
                Cik = DepartedCik,
                FilerCik = DepartedCik,
                Name = "Acquirer Holdings LLC",
                Sic = "9999",
                EntityType = "other",
                FiscalYearEnd = "0630",
                StateOfIncorporation = "NV",
            }
        );

        await harness.Scrape();

        var stored = harness.Issuer(departed.Id);
        stored.Name.Should().Be("OLD Inc");
        stored.Sic.Should().Be("2834");
        stored.EntityType.Should().Be("operating");
        stored.FiscalYearEndMonth.Should().Be(12);
        stored.FiscalYearEndDay.Should().Be(31);
        stored.StateOfIncorporation.Should().BeNull();
        stored.Presentation.Listing.Ticker.Should().Be("OLD");
        stored.Presentation.Listing.Active.Should().BeFalse();
        harness.SavedAccessions().Should().ContainSingle();
    }

    // A stamped departed filer was enumerated already and a followed filer is the live lane's.
    [Fact]
    public async Task ScrapeDocuments_OnlyNeverEnumeratedDepartedFilersGetAPass()
    {
        using var harness = new Harness();
        var stamped = harness.SeedDeparted("DONE", "0000222222", DelistedOn);
        harness.Stamp(stamped.Id, DateTime.UtcNow.AddYears(-2));
        var followed = harness.Seed(
            EquityIssuerSeed.Create(Ticker: "LIVE", Name: "LIVE Inc", Cik: "0000333333")
        );
        harness.Stamp(followed.Id, DateTime.UtcNow);

        await harness.Scrape();

        await harness.SecEdgarClient.DidNotReceiveWithAnyArgs().GetCompanyMetadata(default);
        await harness
            .SecEdgarClient.DidNotReceiveWithAnyArgs()
            .GetCompanyFilings(default, default, default, default);
    }

    [Fact]
    public async Task ScrapeDocuments_DepartedFilersBeyondTheCap_WaitForTheNextDueCycle()
    {
        using var harness = new Harness();
        var older = harness.SeedDeparted("OLDA", "0000444444", new DateOnly(2022, 5, 2));
        var newer = harness.SeedDeparted("OLDB", "0000555555", new DateOnly(2025, 2, 3));
        harness.EdgarAnswers("0000444444", Filing("0000444444", "0000444444-22-000001"));
        harness.EdgarAnswers("0000555555", Filing("0000555555", "0000555555-25-000001"));

        await harness.Scrape();
        // The next cycle inside the interval runs no departed pass.
        await harness.Scrape(resetDepartedThrottle: false);

        harness.IsStamped(newer.Id).Should().BeTrue();
        harness.IsStamped(older.Id).Should().BeFalse();
        await harness.SecEdgarClient.DidNotReceive().GetCompanyMetadata("0000444444");

        await harness.Scrape();

        harness.IsStamped(older.Id).Should().BeTrue();
        harness.SavedAccessions().Should().Equal("0000555555-25-000001", "0000444444-22-000001");
    }

    // An EDGAR reply naming another CIK lists another registrant's filings.
    [Fact]
    public async Task ScrapeDocuments_EdgarAnswersForAnotherCik_StoresNothingAndStampsOnce()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(
            DepartedCik,
            Filing(DepartedCik, "0000111111-24-000001"),
            new CompanyMetadata { Cik = "0000999999", FilerCik = "0000999999" }
        );

        await harness.Scrape();

        harness.SavedAccessions().Should().BeEmpty();
        harness.IsStamped(departed.Id).Should().BeTrue();
        await harness
            .SecEdgarClient.DidNotReceiveWithAnyArgs()
            .GetCompanyFilings(default, default, default, default);
    }

    // EDGAR lists a target's CIK on its acquirer's tender offer as the subject company; that
    // filing is the acquirer's, never the departed filer's.
    [Fact]
    public async Task ScrapeDocuments_SubmissionNamesTheCikOnlyAsSubject_IsNotStored()
    {
        using var harness = new Harness();
        harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(
            DepartedCik,
            Filing(DepartedCik, "0000999999-24-000007"),
            header: SubmissionHeader(filerCik: "0000999999", subjectCik: DepartedCik)
        );

        await harness.Scrape();

        harness.SavedAccessions().Should().BeEmpty();
    }

    [Fact]
    public async Task ScrapeDocuments_FilingStoredUnderAnotherIssuer_IsNeitherFetchedNorStoredAgain()
    {
        using var harness = new Harness();
        harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        var acquirer = harness.Seed(
            EquityIssuerSeed.Create(Ticker: "BUY", Name: "BUY Inc", Cik: "0000777777")
        );
        harness.Stamp(acquirer.Id, DateTime.UtcNow);
        harness.SeedDocument(acquirer.Id, "0000777777-24-000003");
        harness.EdgarAnswers(DepartedCik, Filing(DepartedCik, "0000777777-24-000003"));

        await harness.Scrape();

        harness.SavedAccessions().Should().BeEmpty();
        await harness
            .SecEdgarClient.DidNotReceive()
            .GetDocumentContent(
                Arg.Is<FilingData>(f => f.AccessionNumber == "0000777777-24-000003")
            );
    }

    // A pass EDGAR could not serve read nothing, so the filer stays due rather than stamped as read.
    [Fact]
    public async Task ScrapeDocuments_EdgarUnavailable_LeavesTheFilerDue()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness
            .SecEdgarClient.GetCompanyMetadata(DepartedCik)
            .ThrowsAsync(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));

        await harness.Scrape();

        harness.IsStamped(departed.Id).Should().BeFalse();
    }

    private static FilingData Filing(string cik, string accession) =>
        new()
        {
            Cik = cik,
            AccessionNumber = accession,
            Form = "10-K",
            FilingDate = new DateOnly(2024, 3, 1),
            ReportDate = new DateOnly(2023, 12, 31),
            DocumentUrl = $"https://www.sec.gov/Archives/edgar/data/{cik}/{accession}.txt",
        };

    private static string SubmissionHeader(string filerCik, string subjectCik = null) =>
        "<SEC-HEADER>\nFILED AS OF DATE:\t\t20240301\n"
        + (
            subjectCik == null
                ? ""
                : $"SUBJECT COMPANY:\n\tCOMPANY DATA:\n\t\tCENTRAL INDEX KEY:\t\t\t{subjectCik}\n"
        )
        + $"FILER:\n\tCOMPANY DATA:\n\t\tCENTRAL INDEX KEY:\t\t\t{filerCik}\n</SEC-HEADER>\n<DOCUMENT>body</DOCUMENT>";

    [Fact]
    public async Task ScrapeDocuments_DepartedPass_KeepsArchiveSlicesOffItsIssuerOnly()
    {
        using var harness = new Harness();
        harness.SeedDeparted("OLD", DepartedCik, DelistedOn);
        harness.EdgarAnswers(DepartedCik, Filing(DepartedCik, "0000111111-24-000001"));
        (bool Own, bool Other, bool Open) during = default;
        harness
            .SecEdgarClient.When(client => client.GetCompanyMetadata(DepartedCik))
            .Do(_ =>
                during = (
                    MayEnter(harness.ArchiveSignal, DepartedCik),
                    MayEnter(harness.ArchiveSignal, "0000222222"),
                    IsOpen(harness.ArchiveSignal)
                )
            );

        await harness.Scrape();

        during.Should().Be((false, true, true));
        MayEnter(harness.ArchiveSignal, DepartedCik).Should().BeTrue();
        IsOpen(harness.ArchiveSignal).Should().BeTrue();

        // A cycle that fails while discovering leaves archive work closed until one succeeds.
        harness.FailDiscovery();
        await harness.Scrape();
        IsOpen(harness.ArchiveSignal).Should().BeFalse();
    }

    private static bool MayEnter(SecArchiveWorkSignal signal, string cik)
    {
        using var permit = signal.TryEnterArchive(cik, TimeSpan.Zero);
        return permit != null;
    }

    private static bool IsOpen(SecArchiveWorkSignal signal) =>
        signal.WaitUntilAvailableAsync(CancellationToken.None).IsCompleted;

    private sealed class Harness : IDisposable
    {
        private readonly EquiblesFinancialDbContext _dbContext;
        private readonly List<string> _saved = [];

        public ISecEdgarClient SecEdgarClient { get; } = Substitute.For<ISecEdgarClient>();
        private readonly IDocumentPersistenceService _persistence =
            Substitute.For<IDocumentPersistenceService>();
        private readonly IFilingDiscoveryService _discovery =
            Substitute.For<IFilingDiscoveryService>();

        public SecArchiveWorkSignal ArchiveSignal { get; } = new();

        public Harness()
        {
            var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            _dbContext = new EquiblesFinancialDbContext(
                options,
                new IModuleConfiguration[]
                {
                    new CommonStocksModuleConfiguration(),
                    new DocumentOnlyModuleConfiguration(),
                    new MediaModuleConfiguration(),
                }
            );
            _dbContext.Database.EnsureCreated();
            _discovery
                .DiscoverCompaniesWithNewFilings(default, default)
                .ReturnsForAnyArgs(new List<EquityIssuer>());
            _discovery
                .DiscoverCompaniesFromRecentFeed(default, default)
                .ReturnsForAnyArgs(new List<EquityIssuer>());
            _persistence
                .WhenForAnyArgs(p =>
                    p.Save(
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default,
                        default
                    )
                )
                .Do(call => _saved.Add(call.ArgAt<string>(7)));
        }

        public EquityIssuer Seed(EquityIssuer issuer)
        {
            _dbContext.Set<EquityIssuer>().Add(issuer);
            _dbContext.SaveChanges();
            return issuer;
        }

        public EquityIssuer SeedDeparted(string ticker, string cik, DateOnly delistedOn) =>
            Seed(
                EquityIssuerSeed.Create(
                    Ticker: ticker,
                    Name: $"{ticker} Inc",
                    Cik: cik,
                    Active: false,
                    DelistedOn: delistedOn,
                    Sic: "2834",
                    EntityType: "operating",
                    FiscalYearEndMonth: 12,
                    FiscalYearEndDay: 31
                )
            );

        public void Stamp(Guid issuerId, DateTime at)
        {
            _dbContext
                .Set<CompanyFilingSyncState>()
                .Add(new CompanyFilingSyncState { EquityIssuerId = issuerId, LastSyncedAt = at });
            _dbContext.SaveChanges();
        }

        public void SeedDocument(Guid issuerId, string accession)
        {
            _dbContext
                .Set<Document>()
                .Add(
                    new Document
                    {
                        EquityIssuerId = issuerId,
                        DocumentType = DocumentType.TenK,
                        AccessionNumber = accession,
                        ReportingDate = new DateOnly(2024, 3, 1),
                        ReportingForDate = new DateOnly(2023, 12, 31),
                        ContentId = Guid.NewGuid(),
                    }
                );
            _dbContext.SaveChanges();
        }

        public void EdgarAnswers(
            string cik,
            FilingData filing,
            CompanyMetadata metadata = null,
            string header = null
        )
        {
            SecEdgarClient
                .GetCompanyMetadata(cik)
                .Returns(metadata ?? new CompanyMetadata { Cik = cik, FilerCik = cik });
            SecEdgarClient
                .GetCompanyFilings(cik, "10-K", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
                .Returns([filing]);
            SecEdgarClient
                .GetDocumentContent(
                    Arg.Is<FilingData>(f => f.AccessionNumber == filing.AccessionNumber)
                )
                .Returns(header ?? SubmissionHeader(cik));
        }

        public async Task Scrape(bool resetDepartedThrottle = true)
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
            if (resetDepartedThrottle)
                DocumentScraper.ResetDepartedFilerThrottleForTests();
            _dbContext.ChangeTracker.Clear();
            await BuildScraper().ScrapeDocuments();
            _dbContext.ChangeTracker.Clear();
        }

        public void FailDiscovery() =>
            _discovery
                .DiscoverCompaniesWithNewFilings(default, default)
                .ThrowsAsyncForAnyArgs(new InvalidOperationException("Simulated failure"));

        public List<string> SavedAccessions() => _saved;

        public bool IsStamped(Guid issuerId) =>
            _dbContext.Set<CompanyFilingSyncState>().Any(s => s.EquityIssuerId == issuerId);

        public EquityIssuer Issuer(Guid id) =>
            _dbContext
                .Set<EquityIssuer>()
                .Include(i => i.Presentation)
                    .ThenInclude(p => p.Listing)
                .Single(i => i.Id == id);

        private DocumentScraper BuildScraper()
        {
            var services = new ServiceCollection();
            services.AddSingleton(_dbContext);
            services.AddScoped<EquityIssuerRepository>();
            services.AddScoped<DocumentRepository>();
            services.AddScoped<CompanyFilingSyncStateRepository>();
            services.AddSingleton(Substitute.For<IBus>());
            services.AddScoped<EquityIdentityManager>();
            services.AddScoped<SecRegistrantProfileReader>();
            services.AddSingleton(SecEdgarClient);
            var normalizer = Substitute.For<ISecDocumentHtmlNormalizer>();
            normalizer.Normalize(default).ReturnsForAnyArgs("<p>report</p>");
            services.AddSingleton(normalizer);
            var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
            converter.Convert(default).ReturnsForAnyArgs("# Annual report");
            services.AddSingleton(converter);
            services.AddSingleton(Substitute.For<IPdfTextExtractor>());
            services.AddSingleton(_persistence);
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
                _discovery,
                [],
                Options.Create(
                    new DocumentScraperOptions
                    {
                        UseEventDrivenDiscovery = true,
                        DocumentTypesToSync = [DocumentType.TenK],
                        MaxDepartedFilerPassesPerCycle = 1,
                    }
                ),
                Options.Create(new WorkerOptions { MinSyncDate = new DateTime(2020, 1, 1) }),
                Substitute.For<ILogger<DocumentScraper>>(),
                new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>()),
                archiveSignal: ArchiveSignal
            );
        }

        public void Dispose()
        {
            DocumentScraper.ResetDepartedFilerThrottleForTests();
            _dbContext.Dispose();
        }
    }
}
