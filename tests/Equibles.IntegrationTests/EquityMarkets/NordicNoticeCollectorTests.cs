using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Web;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.HostedService.Services.NordicNotices;
using Equibles.EquityMarkets.Repositories;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.NasdaqNordic;
using Equibles.Integrations.NasdaqNordic.Notices;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.EquityMarkets;

[Collection(ParadeDbCollection.Name)]
public class NordicNoticeCollectorTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateTime LastList = new(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
    private const string Bahnhof = "notice.removal.STO.html";

    private readonly Clock _clock = new();
    private readonly Publisher _publisher = new();

    private ServiceProvider Services() =>
        new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(_clock)
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddScoped<EquityMarketRegistrationRepository>()
            .AddScoped(_ => new NasdaqNordicNoticeClient(new HttpClient(_publisher))
            {
                Pace = new NoWait(),
            })
            .AddSingleton<NordicNoticeArchive>()
            .AddSingleton<NordicNoticeCollector>()
            .BuildServiceProvider();

    // The last good list is of 16 December, so notices count from sixty days before it: 17 October.
    [Fact]
    public async Task TheFirstPass_PagesBackPastTheLastGoodListAndLaterOnesOnlyToTheNewestNotice()
    {
        await RefreshedAt(LastList);
        int[] days = [90, 70, 59, 40, 30, 8, 4];
        foreach (var (ago, id) in days.Select((ago, order) => (ago, 1483001 + order)))
            _publisher.File(id, LastList.AddDays(-ago));
        await using var services = Services();
        var collector = services.GetRequiredService<NordicNoticeCollector>();

        var read = await collector.Collect(CancellationToken.None);

        read.Should().BeEquivalentTo(NasdaqNordicMarket.All);
        // Two notices a page here: the third page reaches one older than needed, and the fourth is not asked for.
        Asked("stockholm").Should().Equal(0, 200, 400);
        (await Keys(NordicNoticeArchive.PageSource))
            .Should()
            .BeEquivalentTo(Enumerable.Range(1483003, 5).Select(Address));

        _publisher.File(1483999, _clock.Now.UtcDateTime);
        _publisher.Forget();
        await collector.Collect(CancellationToken.None);

        // The second page reaches the notice before the newest one seen last time.
        Asked("stockholm").Should().Equal(0, 200);
        _publisher.Pages.Should().Equal(1483999);
        var stored = await services
            .GetRequiredService<NordicNoticeArchive>()
            .Read(LastList, CancellationToken.None);
        stored
            .Should()
            .HaveCount(6)
            .And.OnlyContain(notice =>
                notice.DisclosureId == "1483716"
                && notice.Event.Kind == NasdaqNordicNoticeKind.Removal
            );
    }

    // Stockholm's search answers for the whole group, and another exchange's notice is never opened.
    [Fact]
    public async Task ANoticeOfAnotherExchange_IsNotKept()
    {
        _publisher.File(1483380, _clock.Now.UtcDateTime, publisher: "NASDAQ Iceland hf.");
        await using var services = Services();

        await services.GetRequiredService<NordicNoticeCollector>().Collect(CancellationToken.None);

        (await Keys(NordicNoticeArchive.ItemSource)).Should().BeEmpty();
        _publisher.Pages.Should().BeEmpty();
    }

    [Fact]
    public async Task APageThatFails_StaysOwedAndHoldsTheMarketsBackUntilItHasFailedOften()
    {
        _publisher.File(1483716, _clock.Now.UtcDateTime);
        _publisher.File(1483717, _clock.Now.UtcDateTime, page: null);
        await using var services = Services();
        var collector = services.GetRequiredService<NordicNoticeCollector>();

        (await collector.Collect(CancellationToken.None)).Should().BeEmpty();
        // Not asked for again before its wait is over.
        (await collector.Collect(CancellationToken.None))
            .Should()
            .BeEmpty();
        _publisher.Pages.Should().BeEquivalentTo([1483716L, 1483717L]);
        _clock.Now = _clock.Now.AddHours(1);
        (await collector.Collect(CancellationToken.None)).Should().BeEmpty();
        _clock.Now = _clock.Now.AddHours(1);
        (await collector.Collect(CancellationToken.None)).Should().HaveCount(3);

        _publisher.File(1483717, _clock.Now.UtcDateTime);
        _clock.Now = _clock.Now.AddHours(1);
        await collector.Collect(CancellationToken.None);
        (await services.GetRequiredService<NordicNoticeArchive>().GetUnread(CancellationToken.None))
            .Should()
            .BeEmpty();
    }

    // One market's search says nothing about another's, and what is here is followed again once a search that was read
    // back keeps failing.
    [Fact]
    public async Task AMarketWhoseSearchFails_IsNotFollowedUntilItIsReadBack()
    {
        await using var services = Services();
        var collector = services.GetRequiredService<NordicNoticeCollector>();
        var others = new[] { NasdaqNordicMarket.Stockholm, NasdaqNordicMarket.Copenhagen };

        _publisher.Refuses = NasdaqNordicMarket.Helsinki;
        for (var pass = 0; pass < 4; pass++)
            (await collector.Collect(CancellationToken.None)).Should().BeEquivalentTo(others);
        _publisher.Refuses = null;
        (await collector.Collect(CancellationToken.None)).Should().HaveCount(3);
        _publisher.Refuses = NasdaqNordicMarket.Helsinki;
        for (var pass = 0; pass < 2; pass++)
            (await collector.Collect(CancellationToken.None)).Should().BeEquivalentTo(others);

        (await collector.Collect(CancellationToken.None)).Should().HaveCount(3);
    }

    private List<int> Asked(string slug) =>
        _publisher
            .Searches.Where(search =>
                search.Market.Slug == slug && search.Board == NasdaqNordicCategory.MainMarket
            )
            .Select(search => search.Start)
            .ToList();

    private static string Address(int id) =>
        $"https://view.news.eu.nasdaq.com/view?id={id}&lang=en";

    private async Task RefreshedAt(DateTime at)
    {
        DbContext.AddRange(
            NasdaqNordicMarket.All.Select(nasdaq => new EquityMarketRegistration
            {
                Code = NordicNoticeApplier.Market(nasdaq).Code,
                DirectoryRefreshedAt = at,
                UpdatedAt = at,
            })
        );
        await DbContext.SaveChangesAsync();
    }

    private Task<List<string>> Keys(string source) =>
        DbContext
            .Set<EquityDirectorySourceRecord>()
            .Where(record => record.Source == source)
            .Select(record => record.SourceRecordKey)
            .ToListAsync();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NoWait : IRateLimiter
    {
        public bool IsThrottled => false;

        public Task WaitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void PauseFor(TimeSpan duration) { }
    }

    // Answers Stockholm's main-market search with the notices filed here, newest first and two a page, every other search
    // with nothing, and each notice with a recorded page.
    private sealed class Publisher : HttpMessageHandler
    {
        private readonly Dictionary<long, (DateTime At, string Publisher, string Page)> _filed = [];

        public NasdaqNordicMarket Refuses { get; set; }
        public List<long> Pages { get; } = [];
        public List<(
            NasdaqNordicMarket Market,
            NasdaqNordicCategory Board,
            int Start
        )> Searches { get; } = [];

        public void File(
            long id,
            DateTime publishedAt,
            string page = Bahnhof,
            string publisher = "Nasdaq Stockholm AB"
        ) => _filed[id] = (publishedAt, publisher, page);

        public void Forget()
        {
            Pages.Clear();
            Searches.Clear();
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var asked = HttpUtility.ParseQueryString(request.RequestUri.Query);
            var body =
                request.RequestUri.Host == "api.news.eu.nasdaq.com"
                    ? Search(asked["market"], asked["cnscategory"], int.Parse(asked["start"]))
                    : await Page(long.Parse(asked["id"]));
            return new HttpResponseMessage(
                body == null ? HttpStatusCode.NotFound : HttpStatusCode.OK
            )
            {
                Content = new StringContent(body ?? ""),
                RequestMessage = request,
            };
        }

        private string Search(string filedUnder, string category, int start)
        {
            var market = NasdaqNordicMarket.All.Single(known => known.NoticeMarket == filedUnder);
            var board = NasdaqNordicMarket.Categories.Single(known =>
                market.NoticeCategory(known) == category
            );
            Searches.Add((market, board, start));
            if (market == Refuses)
                return null;
            var answers =
                market == NasdaqNordicMarket.Stockholm && board == NasdaqNordicCategory.MainMarket;
            var items = _filed
                .Where(_ => answers)
                .OrderByDescending(notice => notice.Value.At)
                .Skip(start / NasdaqNordicNoticeClient.SearchPageSize * 2)
                .Take(2)
                .Select(notice => new
                {
                    disclosureId = notice.Key,
                    headline = "Notice",
                    language = "en",
                    languages = new[] { "en" },
                    cnsCategory = category,
                    company = notice.Value.Publisher,
                    market = filedUnder,
                    // Central European winter and summer time.
                    published = TimeZoneInfo
                        .ConvertTimeFromUtc(
                            notice.Value.At,
                            TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm")
                        )
                        .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                });
            return JsonSerializer.Serialize(new { results = new { item = items }, count = 10000 });
        }

        private async Task<string> Page(long id)
        {
            Pages.Add(id);
            return _filed[id].Page is not { } name
                ? null
                : await System.IO.File.ReadAllTextAsync(
                    Path.Combine(
                        AppContext.BaseDirectory,
                        "TestAssets",
                        "EquityMarkets",
                        "NasdaqNordic",
                        name
                    )
                );
        }
    }
}
