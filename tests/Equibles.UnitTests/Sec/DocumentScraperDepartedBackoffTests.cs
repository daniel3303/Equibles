using System.Net;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.InsiderTrading.BusinessLogic;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Repositories;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Prices.Data;
using Equibles.Prices.Repositories;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

// The scraper and the feed discovery keep their cycle memos in static fields, so nothing else may run beside these.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SecScrapeCycleCollection
{
    public const string Name = "SEC scrape cycle";
}

// A departed filer's request that EDGAR answered 502 or 504 kept the one scraping thread in its backoff
// for eight minutes, and no filing accepted meanwhile was seen. The scraper, the feed discovery, the
// Form 4 processor, the image capture and the EDGAR client here are the real ones. Only HTTP and time are
// scripted.
[Collection(SecScrapeCycleCollection.Name)]
public class DocumentScraperDepartedBackoffTests
{
    private const string DepartedCik = "0000111111";
    private const string LiveCik = "0000333333";
    private const string DepartedAccession = "0000111111-24-000001";
    private const string FreshAccession = "0000333333-26-000001";
    private const string Departed = $"{DepartedAccession}.txt";
    private const string Fresh = $"{FreshAccession}.txt";
    private const string Feed = "output=atom";
    private const string DepartedImages = "/000011111124000001/";
    private static readonly DateOnly DelistedOn = new(2024, 6, 28);
    private static readonly string[] AllImages = ["g1.jpg", "g2.jpg", "g3.jpg"];

    // 2026-01-14 12:00 Eastern, outside the feed's 06:00 release sweep.
    private static readonly DateTimeOffset Start = new(2026, 1, 14, 17, 0, 0, TimeSpan.Zero);

    // The eight failures EDGAR gave one request, as recorded for a Form 4 and two images of registration
    // statements. The feed went unread for 517, 547 and 516 seconds.
    public static TheoryData<string, string, HttpStatusCode, int, double[]> Recorded =>
        new()
        {
            { "4", Departed, HttpStatusCode.BadGateway, 1, [0, 3, 7, 15, 31, 63, 127, 255, 511] },
            {
                "S-4/A",
                DepartedImages + "g2.jpg",
                HttpStatusCode.GatewayTimeout,
                0,
                [0, 2, 6, 14, 30, 62, 126, 254, 510]
            },
            {
                "S-4/A",
                DepartedImages + "g3.jpg",
                HttpStatusCode.BadGateway,
                1,
                [0, 3, 7, 15, 31, 63, 127, 255, 511]
            },
        };

    [Theory]
    [MemberData(nameof(Recorded))]
    public async Task DepartedRequest_EightServerErrors_FreshFilingsAreReadMeanwhile(
        string form,
        string failing,
        HttpStatusCode status,
        int firstAnswerSeconds,
        double[] sentAt
    )
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted(form);
        var live = harness.SeedLive();
        harness.Edgar.Fail(failing, status, times: 8, firstTakes: firstAnswerSeconds);
        harness.Edgar.FreshFilingAt = 40;

        await harness.Scrape();

        // The original request kept its attempts and its waits.
        harness.Edgar.SentAt(failing).Should().Equal(sentAt);
        // The feed was read all through them, and the filing accepted at 40 s was stored by 60 s.
        var polls = harness.Edgar.SentAt(Feed);
        polls.Zip(polls.Skip(1), (a, b) => b - a).Max().Should().BeLessThanOrEqualTo(20);
        polls.Max().Should().BeGreaterThan(480);
        var fresh = harness.Documents.Single(d => d.Accession == FreshAccession);
        fresh.At.Should().BeInRange(40, 60);
        // Both filings were stored once and whole, and both companies read as synced.
        harness.StoredAccessions().Should().BeEquivalentTo(FreshAccession, DepartedAccession);
        harness
            .Documents.Should()
            .OnlyContain(d => !d.ImagesIncomplete && d.Images.SequenceEqual(AllImages));
        harness.IsStamped(departed).Should().BeTrue();
        harness.LastSyncedAt(live).Should().BeAfter(Start.UtcDateTime);
    }

    // The outage that holds the departed request holds the poll too, which retries in its own time, alone.
    [Fact]
    public async Task DepartedRequest_FeedPollFailsMeanwhile_IsRetriedAloneAndDelaysNothingElse()
    {
        using var harness = new Harness();
        harness.SeedDeparted("S-4/A");
        harness.SeedLive();
        harness.Edgar.Fail(DepartedImages + "g2.jpg", HttpStatusCode.BadGateway, times: 8);
        harness.Edgar.Fail(Feed, HttpStatusCode.BadGateway, times: 4, from: 65);
        harness.Edgar.FreshFilingAt = 40;

        await harness.Scrape();

        harness
            .Edgar.SentFrom(65)
            .Take(5)
            .Should()
            .Equal((72, Feed), (74, Feed), (78, Feed), (86, Feed), (102, Feed));
        harness
            .Edgar.SentAt(DepartedImages + "g2.jpg")
            .Should()
            .Equal(0, 2, 6, 14, 30, 62, 126, 254, 510);
        harness.StoredAccessions().Should().BeEquivalentTo(FreshAccession, DepartedAccession);
    }

    // The poll between two departed filings is outside any fresh pass, so nothing but its own guard keeps
    // its backoffs from starting a second poll.
    [Fact]
    public async Task PollBetweenDepartedFilings_ServerErrors_NeverPollsInsideItself()
    {
        using var harness = new Harness();
        harness.SeedDeparted("S-4/A");
        harness.SeedLive();
        harness.Edgar.Takes($"CIK{DepartedCik}.json", 30);
        harness.Edgar.Fail(Feed, HttpStatusCode.BadGateway, times: 6, from: 30);

        await harness.Scrape();

        harness
            .Edgar.SentFrom(30)
            .Take(7)
            .Should()
            .Equal(
                (30, Feed),
                (32, Feed),
                (36, Feed),
                (44, Feed),
                (60, Feed),
                (92, Feed),
                (156, Feed)
            );
    }

    [Fact]
    public async Task DepartedRequest_FreshFilingFailsMeanwhile_IsRetriedAloneAndStored()
    {
        using var harness = new Harness();
        harness.SeedDeparted("4");
        harness.SeedLive();
        harness.Edgar.Fail(Departed, HttpStatusCode.BadGateway, times: 5);
        harness.Edgar.Fail(Fresh, HttpStatusCode.GatewayTimeout, times: 5);
        harness.Edgar.FreshFilingAt = 15;

        await harness.Scrape();

        var firstRead = harness.Edgar.SentAt(Fresh)[0];
        harness
            .Edgar.SentAt(Fresh)
            .Should()
            .Equal(new[] { 0, 2, 6, 14, 30, 62 }.Select(at => firstRead + at));
        // Nothing else was asked meanwhile. The fresh filing took longer than the wait it ran in, and the
        // departed request followed it without a wait of its own.
        harness
            .Edgar.SentFrom(firstRead)
            .Select(r => r.Url)
            .SkipWhile(url => url != Fresh)
            .Take(10)
            .Should()
            .Equal(
                Fresh,
                Fresh,
                Fresh,
                Fresh,
                Fresh,
                Fresh,
                "/g1.jpg",
                "/g2.jpg",
                "/g3.jpg",
                Departed
            );
        harness.StoredAccessions().Should().BeEquivalentTo(FreshAccession, DepartedAccession);
    }

    // A departed filer stores only what names it as a filer, through its bound. A followed company stores
    // what its list holds. Neither rule may leak into the other pass.
    [Fact]
    public async Task DepartedRequest_FreshPassMeanwhile_KeepsTheRulesOfEachPass()
    {
        using var harness = new Harness();
        harness.SeedDeparted("S-4/A");
        harness.SeedLive();
        harness.Edgar.OtherFilers.UnionWith([FreshAccession, "0000111111-24-000002"]);
        harness.Edgar.MoreDeparted.AddRange([
            ("0000111111-24-000002", "S-4/A", "2024-07-02"),
            ("0000111111-24-000003", "S-4/A", "2024-07-03"),
            ("0000111111-24-000004", "S-4/A", "2025-01-02"),
        ]);
        harness.Edgar.Fail(Departed, HttpStatusCode.BadGateway, times: 6);
        harness.Edgar.FreshFilingAt = 15;

        await harness.Scrape();

        harness
            .Documents.Select(d => d.Accession)
            .Should()
            .Equal(FreshAccession, DepartedAccession, "0000111111-24-000003");
    }

    [Fact]
    public async Task DepartedForm4_StoredByAnotherPassDuringTheWait_IsNotStoredTwice()
    {
        using var harness = new Harness();
        harness.SeedDeparted("4");
        harness.SeedLive();
        harness.Edgar.Fail(Departed, HttpStatusCode.BadGateway, times: 5);
        harness.Clock.OnWait = () =>
        {
            if (harness.Clock.Elapsed.TotalSeconds >= 20)
                harness.StoreDepartedForm4Once();
        };

        await harness.Scrape();

        harness.StoredAccessions().Should().Equal(DepartedAccession);
    }

    // Every other caller waits as before, here a followed company's own full pass.
    [Fact]
    public async Task FollowedCompanyRequest_ServerErrors_PollsNothingMeanwhile()
    {
        using var harness = new Harness();
        harness.SeedLive(synced: false);
        harness.Edgar.FreshFilingAt = 0;
        harness.Edgar.IsFreshFlagged = false;
        harness.Edgar.Fail(Fresh, HttpStatusCode.BadGateway, times: 8);

        await harness.Scrape();

        harness.Edgar.SentAt(Fresh).Should().Equal(0, 2, 6, 14, 30, 62, 126, 254, 510);
        harness.Edgar.SentAt(Feed).Should().Equal(0);
        harness.StoredAccessions().Should().Equal(FreshAccession);
    }

    [Fact]
    public async Task DepartedRequest_PollIntervalOfZero_KeepsTheDefaultCadence()
    {
        using var harness = new Harness { PollSeconds = 0 };
        harness.SeedDeparted("4");
        harness.SeedLive();
        harness.Edgar.Fail(Departed, HttpStatusCode.BadGateway, times: 8);

        await harness.Scrape();

        harness.Edgar.SentAt(Departed).Should().HaveCount(9);
        harness.Edgar.SentAt(Feed).Count.Should().BeInRange(50, 62);
    }

    [Fact]
    public async Task DepartedRequest_HostStopsDuringTheWait_EndsTheCycleAtOnce()
    {
        using var harness = new Harness();
        var departed = harness.SeedDeparted("4");
        harness.SeedLive();
        harness.Edgar.Fail(Departed, HttpStatusCode.BadGateway, times: 8);
        harness.Clock.OnWait = () =>
        {
            if (harness.Clock.Elapsed.TotalSeconds >= 40)
                harness.HostStop.Cancel();
        };

        var scrape = () => harness.Scrape();

        await scrape.Should().ThrowAsync<OperationCanceledException>();
        harness.Clock.Elapsed.TotalSeconds.Should().Be(40);
        harness.StoredAccessions().Should().BeEmpty();
        harness.IsStamped(departed).Should().BeFalse();
    }

    // The company record is read without a token, so only the scope can tell that request the cycle ended.
    [Fact]
    public async Task DepartedRequest_CycleStopsWhileAFreshPassRetries_EndsTheCycleAtOnce()
    {
        using var harness = new Harness();
        using var cycle = new CancellationTokenSource();
        var departed = harness.SeedDeparted("4");
        var live = harness.SeedLive();
        harness.Edgar.Fail(Departed, HttpStatusCode.BadGateway, times: 8);
        harness.Edgar.Fail($"CIK{LiveCik}.json", HttpStatusCode.BadGateway, times: 8);
        harness.Edgar.FreshFilingAt = 15;
        harness.Clock.OnWait = () =>
        {
            if (harness.Edgar.SentAt($"CIK{LiveCik}.json").Count == 3)
                cycle.Cancel();
        };

        var scrape = () => harness.Scrape(cycle.Token);

        await scrape.Should().ThrowAsync<OperationCanceledException>();
        harness.Edgar.SentAt($"CIK{LiveCik}.json").Should().HaveCount(3);
        harness.IsStamped(departed).Should().BeFalse();
        harness.LastSyncedAt(live).Should().Be(Start.UtcDateTime);
    }

    private sealed class ModuleConfiguration : IModuleConfiguration
    {
        public void ConfigureEntities(ModelBuilder builder)
        {
            builder.Entity<BackfillState>();
            builder.Entity<FailedFilingIngest>();
        }
    }

    /// <summary>EDGAR over HTTP, with two filers, their filings and the latest-filings feed.</summary>
    private sealed class ScriptedEdgar(BackoffClock clock) : HttpMessageHandler
    {
        private readonly List<Outage> _outages = [];
        private readonly Dictionary<string, double> _slow = [];
        private readonly List<(double At, string Url)> _requests = [];

        public string DepartedForm { get; set; }
        public List<(string Accession, string Form, string FiledOn)> MoreDeparted { get; } = [];

        /// <summary>Filings whose header names another company as the filer.</summary>
        public HashSet<string> OtherFilers { get; } = [];

        /// <summary>When the followed company's filing is accepted, in seconds.</summary>
        public double FreshFilingAt { get; set; } = double.MaxValue;
        public bool IsFreshFlagged { get; set; } = true;

        public void Fail(
            string urlEnd,
            HttpStatusCode status,
            int times,
            double firstTakes = 0,
            double from = 0
        ) =>
            _outages.Add(
                new Outage
                {
                    UrlEnd = urlEnd,
                    Status = status,
                    Left = times,
                    FirstTakes = firstTakes,
                    From = from,
                }
            );

        public void Takes(string urlEnd, double seconds) => _slow[urlEnd] = seconds;

        public List<double> SentAt(string urlEnd) =>
            _requests.Where(r => r.Url.EndsWith(urlEnd)).Select(r => r.At).ToList();

        /// <summary>Every request from then on, its address cut to the file name.</summary>
        public IEnumerable<(double At, string Url)> SentFrom(double at) =>
            _requests
                .Where(r => r.At >= at)
                .Select(r =>
                    (
                        r.At,
                        r.Url.EndsWith(Feed) ? Feed
                        : r.Url.EndsWith(".jpg") ? r.Url[r.Url.LastIndexOf('/')..]
                        : r.Url[(r.Url.LastIndexOf('/') + 1)..]
                    )
                );

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!.ToString();
            var now = clock.Elapsed.TotalSeconds;
            _requests.Add((now, url));
            foreach (var (urlEnd, seconds) in _slow)
                if (url.EndsWith(urlEnd))
                    clock.Advance(TimeSpan.FromSeconds(seconds));
            var outage = _outages.Find(o => url.EndsWith(o.UrlEnd) && o.Left > 0 && now >= o.From);
            if (outage != null)
            {
                outage.Left--;
                clock.Advance(TimeSpan.FromSeconds(outage.FirstTakes));
                outage.FirstTakes = 0;
                return Task.FromResult(new HttpResponseMessage(outage.Status));
            }
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Body(url)),
                }
            );
        }

        private bool FreshAccepted => clock.Elapsed.TotalSeconds >= FreshFilingAt;

        private string Body(string url)
        {
            if (url.EndsWith(Feed))
                return LatestFilings();
            if (url.EndsWith($"CIK{DepartedCik}.json"))
                return Submissions(
                    DepartedCik,
                    [(DepartedAccession, DepartedForm, "2024-07-01"), .. MoreDeparted]
                );
            if (url.EndsWith($"CIK{LiveCik}.json"))
                return FreshAccepted
                    ? Submissions(LiveCik, (FreshAccession, "8-K", "2026-01-14"))
                    : Submissions(LiveCik);
            if (url.EndsWith(".jpg"))
                return "image";
            var accession = url[(url.LastIndexOf('/') + 1)..].Replace(".txt", "");
            if (accession == FreshAccession)
                return Submission(accession, LiveCik, "8-K");
            return DepartedForm == "4"
                ? OwnershipXml
                : Submission(accession, DepartedCik, DepartedForm);
        }

        private string LatestFilings() =>
            "<feed xmlns=\"http://www.w3.org/2005/Atom\">"
            + (
                FreshAccepted && IsFreshFlagged
                    ? $"""
                        <entry>
                          <title>8-K - LIVE Inc ({LiveCik}) (Filer)</title>
                          <category term="8-K" />
                          <id>urn:tag:sec.gov,2008:accession-number={FreshAccession}</id>
                          <updated>2026-01-14T12:00:40-05:00</updated>
                        </entry>
                        """
                    : ""
            )
            + "</feed>";

        private static string Submissions(
            string cik,
            params (string Accession, string Form, string FiledOn)[] filings
        ) =>
            JsonConvert.SerializeObject(
                new
                {
                    cik,
                    name = "Filer",
                    sic = "2834",
                    entityType = "operating",
                    fiscalYearEnd = "1231",
                    filings = new
                    {
                        recent = new
                        {
                            accessionNumber = filings.Select(f => f.Accession),
                            filingDate = filings.Select(f => f.FiledOn),
                            reportDate = filings.Select(f => f.FiledOn),
                            form = filings.Select(f => f.Form),
                            primaryDocument = filings.Select(_ => "main.htm"),
                        },
                    },
                }
            );

        private string Submission(string accession, string filerCik, string form) =>
            // The header is indented with tabs, as EDGAR writes it.
            "<SEC-HEADER>\nFILER:\n\tCOMPANY DATA:\n\t\tCENTRAL INDEX KEY:\t\t\t"
            + (OtherFilers.Contains(accession) ? "0000777777" : filerCik)
            + "\n</SEC-HEADER>\n"
            + $"""
                <DOCUMENT>
                <TYPE>{form}
                <FILENAME>main.htm
                <TEXT>
                <html><body><p>Report</p>
                <img src="g1.jpg"><img src="g2.jpg"><img src="g3.jpg">
                </body></html>
                </TEXT>
                </DOCUMENT>
                <DOCUMENT>
                <TYPE>EX-99.1
                <FILENAME>exhibit.htm
                <TEXT>
                <html><body><p>Exhibit</p></body></html>
                </TEXT>
                </DOCUMENT>
                """;

        private const string OwnershipXml = $"""
            <ownershipDocument>
              <documentType>4</documentType>
              <issuer><issuerCik>{DepartedCik}</issuerCik></issuer>
              <reportingOwner>
                <reportingOwnerId>
                  <rptOwnerCik>0009999999</rptOwnerCik>
                  <rptOwnerName>Doe John</rptOwnerName>
                </reportingOwnerId>
              </reportingOwner>
              <nonDerivativeTable>
                <nonDerivativeTransaction>
                  <securityTitle><value>Common Stock</value></securityTitle>
                  <transactionDate><value>2024-06-28</value></transactionDate>
                  <transactionCoding><transactionCode>D</transactionCode></transactionCoding>
                  <transactionAmounts>
                    <transactionShares><value>100</value></transactionShares>
                    <transactionPricePerShare><value>10</value></transactionPricePerShare>
                  </transactionAmounts>
                </nonDerivativeTransaction>
              </nonDerivativeTable>
            </ownershipDocument>
            """;

        private sealed class Outage
        {
            public string UrlEnd { get; init; }
            public HttpStatusCode Status { get; init; }
            public double From { get; init; }
            public int Left { get; set; }
            public double FirstTakes { get; set; }
        }
    }

    private sealed record StoredDocument(
        double At,
        string Accession,
        IReadOnlyList<string> Images,
        bool ImagesIncomplete
    );

    private sealed class Harness : IDisposable
    {
        private readonly DbContextOptions<EquiblesFinancialDbContext> _dbOptions =
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        private readonly IDocumentPersistenceService _persistence =
            Substitute.For<IDocumentPersistenceService>();
        private Guid _departedId;

        public BackoffClock Clock { get; } = new(Start);
        public ScriptedEdgar Edgar { get; }
        public CancellationTokenSource HostStop { get; } = new();
        public List<StoredDocument> Documents { get; } = [];
        public int PollSeconds { get; init; } = 10;

        public Harness()
        {
            Edgar = new ScriptedEdgar(Clock);
            Reset();
            _persistence
                .GetKnownFilingKeys(default, default, default, default)
                .ReturnsForAnyArgs(_ => ([.. Documents.Select(d => d.Accession)], []));
            _persistence
                .WhenForAnyArgs(p =>
                    p.Save(default, default, default, default, default, default, default)
                )
                .Do(call =>
                {
                    var page = call.ArgAt<AsFiledHtmlCaptureResult>(10);
                    Documents.Add(
                        new StoredDocument(
                            Clock.Elapsed.TotalSeconds,
                            call.ArgAt<string>(7),
                            [.. page.Images.Select(image => image.FileName)],
                            page.ImagesIncomplete
                        )
                    );
                });
        }

        private EquiblesFinancialDbContext NewContext() =>
            new(
                _dbOptions,
                new IModuleConfiguration[]
                {
                    new CommonStocksModuleConfiguration(),
                    new CorporateActionsModuleConfiguration(),
                    new DocumentOnlyModuleConfiguration(),
                    new MediaModuleConfiguration(),
                    new InsiderTradingModuleConfiguration(),
                    new PricesModuleConfiguration(),
                    new ModuleConfiguration(),
                }
            );

        public Guid SeedDeparted(string form)
        {
            Edgar.DepartedForm = form;
            _departedId = Seed(
                EquityIssuerSeed.Create(
                    Ticker: "OLD",
                    Name: "OLD Inc",
                    Cik: DepartedCik,
                    Active: false,
                    DelistedOn: DelistedOn
                )
            );
            return _departedId;
        }

        public Guid SeedLive(bool synced = true)
        {
            var id = Seed(EquityIssuerSeed.Create(Ticker: "LIVE", Name: "LIVE Inc", Cik: LiveCik));
            if (!synced)
                return id;
            using var context = NewContext();
            context.Add(
                new CompanyFilingSyncState { EquityIssuerId = id, LastSyncedAt = Start.UtcDateTime }
            );
            context.SaveChanges();
            return id;
        }

        /// <summary>What a pass that ran during the wait leaves behind.</summary>
        public void StoreDepartedForm4Once()
        {
            using var context = NewContext();
            if (context.Set<InsiderTransaction>().IgnoreQueryFilters().Any())
                return;
            context.Add(
                new InsiderTransaction
                {
                    InsiderOwner = new InsiderOwner { OwnerCik = "0009999999", Name = "Doe John" },
                    EquityIssuerId = _departedId,
                    AccessionNumber = DepartedAccession,
                    SecurityTitle = "Common Stock",
                    TransactionCode = TransactionCode.Sale,
                    TransactionDate = DelistedOn,
                    FilingDate = new DateOnly(2024, 7, 1),
                    ParserVersion = InsiderTransaction.CurrentParserVersion,
                    Notes = [],
                }
            );
            context.SaveChanges();
        }

        public bool IsStamped(Guid issuerId) => LastSyncedAt(issuerId) != null;

        public DateTime? LastSyncedAt(Guid issuerId)
        {
            using var context = NewContext();
            return context
                .Set<CompanyFilingSyncState>()
                .SingleOrDefault(s => s.EquityIssuerId == issuerId)
                ?.LastSyncedAt;
        }

        private Guid Seed(EquityIssuer issuer)
        {
            using var context = NewContext();
            context.Add(issuer);
            context.SaveChanges();
            return issuer.Id;
        }

        public List<string> StoredAccessions()
        {
            using var context = NewContext();
            return
            [
                .. Documents.Select(d => d.Accession),
                .. context
                    .Set<InsiderTransaction>()
                    .IgnoreQueryFilters()
                    .Select(t => t.AccessionNumber),
            ];
        }

        public Task Scrape(CancellationToken cancellationToken = default) =>
            BuildScraper().ScrapeDocuments(cancellationToken);

        private DocumentScraper BuildScraper()
        {
            var options = Options.Create(
                new DocumentScraperOptions
                {
                    DocumentTypesToSync =
                    [
                        DocumentType.FormFour,
                        DocumentType.SFourA,
                        DocumentType.EightK,
                    ],
                    MaxDepartedFilerPassesPerCycle = 1,
                    RecentFeedPollSeconds = PollSeconds,
                }
            );
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string> { ["Sec:ContactEmail"] = "test@example.com" }
                )
                .Build();
            var lifetime = Substitute.For<IHostApplicationLifetime>();
            lifetime.ApplicationStopping.Returns(HostStop.Token);
            var limiter = new RateLimiter(10_000, TimeSpan.FromSeconds(1));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(lifetime);
            services.AddScoped(_ => NewContext());
            services.AddScoped<ISecEdgarClient>(provider => new SecEdgarClient(
                limiter,
                new HttpClient(Edgar, disposeHandler: false),
                provider.GetRequiredService<ILogger<SecEdgarClient>>(),
                configuration,
                lifetime,
                Clock
            ));
            services.AddScoped<EquityIssuerRepository>();
            services.AddScoped<DocumentRepository>();
            services.AddScoped<CompanyFilingSyncStateRepository>();
            services.AddScoped<BackfillStateRepository>();
            services.AddScoped<FailedFilingIngestRepository>();
            services.AddScoped<InsiderOwnerRepository>();
            services.AddScoped<InsiderTransactionRepository>();
            services.AddScoped<InsiderFilingRepository>();
            services.AddScoped<EquityDailyStockPriceRepository>();
            services.AddScoped<StockSplitRepository>();
            services.AddScoped<InsiderTransactionPriceValidator>();
            services.AddScoped<EquityIdentityManager>();
            services.AddScoped<SecRegistrantProfileReader>();
            services.AddSingleton(Substitute.For<IFileManager>());
            services.AddSingleton(Substitute.For<IBus>());
            services.AddSingleton(_persistence);
            services.AddSingleton(Substitute.For<IPdfTextExtractor>());
            var normalizer = Substitute.For<ISecDocumentHtmlNormalizer>();
            normalizer.Normalize(default).ReturnsForAnyArgs("<p>report</p>");
            services.AddSingleton(normalizer);
            var converter = Substitute.For<ISecDocumentHtmlToMarkdownConverter>();
            converter.Convert(default).ReturnsForAnyArgs("# Report");
            services.AddSingleton(converter);
            services.AddSingleton(Options.Create(new XbrlCaptureOptions()));
            services.AddSingleton(Options.Create(new AsFiledHtmlCaptureOptions()));
            services.AddScoped<XbrlEnvelopeCaptureService>();
            services.AddScoped<AsFiledHtmlCaptureService>();
            var provider = services.BuildServiceProvider();
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var errors = new ErrorReporter(scopes, Substitute.For<ILogger<ErrorReporter>>());

            return new DocumentScraper(
                scopes,
                Substitute.For<ICompanySyncService>(),
                new FilingDiscoveryService(
                    provider.GetRequiredService<ISecEdgarClient>(),
                    new BackfillStateRepository(NewContext()),
                    options,
                    Substitute.For<ILogger<FilingDiscoveryService>>(),
                    clock: Clock
                ),
                [
                    new InsiderTradingFilingProcessor(
                        scopes,
                        Substitute.For<ILogger<InsiderTradingFilingProcessor>>(),
                        errors
                    ),
                ],
                options,
                Options.Create(new WorkerOptions { MinSyncDate = new DateTime(2020, 1, 1) }),
                Substitute.For<ILogger<DocumentScraper>>(),
                errors,
                lifetime,
                clock: Clock
            );
        }

        private static void Reset()
        {
            DocumentScraper.ResetCompanySyncThrottleForTests();
            DocumentScraper.ResetDepartedFilerThrottleForTests();
            DocumentScraper.ResetDepartedFilerTurnsForTests();
            FilingDiscoveryService.ResetCrossCycleStateForTests();
        }

        public void Dispose()
        {
            Reset();
            HostStop.Dispose();
        }
    }
}
