using System.Net;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.EquityMarkets.HostedService.Configuration;
using Equibles.EquityMarkets.HostedService.Services.NordicNotices;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.NasdaqNordic.Notices;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.IntegrationTests.EquityMarkets;

[Collection(ParadeDbCollection.Name)]
public class NordicNoticeCollectorTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Ovaro = "b2b2926568cd757ed5bb8a131ec8dc0e0";
    private const string Fastator = "b792dbfc382b1ae8446f184a353cd8460";
    private const string FastatorInTheMainFeed = "b0597a844c6194f1e8d8386ed72ef1402";
    private const string Impero = "bef400fd3a74370622d2c1a78fecfaed8";

    private readonly Clock _clock = new();
    private readonly Publisher _publisher = new();
    private readonly Warnings _warnings = new();

    private ServiceProvider Services(params string[] extraAddresses) =>
        new ServiceCollection()
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton<ILogger<NordicNoticeCollector>>(_warnings)
            .AddSingleton(
                Options.Create(
                    new EquityMarketsScraperOptions { NordicNoticeAddresses = [.. extraAddresses] }
                )
            )
            .AddScoped<EquiblesFinancialDbContext>(_ => Fixture.CreateDbContext())
            .AddScoped<EquityDirectorySourceRecordRepository>()
            .AddScoped(_ => new NasdaqNordicNoticeClient(new HttpClient(_publisher))
            {
                FeedPace = new NoWait(),
                PagePace = new NoWait(),
            })
            .AddSingleton<NordicNoticeArchive>()
            .AddSingleton<NordicNoticeCollector>()
            .BuildServiceProvider();

    [Fact]
    public async Task EveryShareNotice_IsKeptAndItsPageAskedForUntilItAnswers()
    {
        await using var services = Services();
        var collector = services.GetRequiredService<NordicNoticeCollector>();

        await collector.Collect(CancellationToken.None);
        await collector.Collect(CancellationToken.None);

        // Ten of the feeds' forty items are share notices; the publisher answers for four of their pages.
        (await Keys(NordicNoticeArchive.ItemSource))
            .Should()
            .HaveCount(10);
        _publisher.Pages.Should().HaveCount(10).And.OnlyHaveUniqueItems();
        (await Keys(NordicNoticeArchive.PageSource))
            .Should()
            .BeEquivalentTo(
                new[] { Ovaro, Fastator, FastatorInTheMainFeed, Impero }.Select(Address)
            );

        // The feeds move on, and a page that failed is still owed: not at once, but once its wait is over.
        _publisher.FeedChange = feed => Regex.Replace(feed, "view\\?id=b", "view?id=c");
        _publisher.Pages.Clear();
        await collector.Collect(CancellationToken.None);
        _publisher.Pages.Should().OnlyContain(id => id.StartsWith('c'));
        _publisher.Pages.Clear();
        _publisher.AnswersEveryPage = true;
        _clock.Now = _clock.Now.AddHours(1);
        await collector.Collect(CancellationToken.None);
        await collector.Collect(CancellationToken.None);

        _publisher.Pages.Should().Contain(id => id.StartsWith('b')).And.NotContain(Ovaro);
        (await services.GetRequiredService<NordicNoticeArchive>().GetUnread(CancellationToken.None))
            .Should()
            .BeEmpty();
        var stored = await services
            .GetRequiredService<NordicNoticeArchive>()
            .Read(_clock.Now.UtcDateTime.AddYears(-1), CancellationToken.None);
        stored
            .Single(notice => notice.Address.Id == Ovaro)
            .Event.Should()
            .BeEquivalentTo(
                new
                {
                    Kind = NasdaqNordicNoticeKind.Move,
                    Isin = "FI4000349113",
                    Symbol = "OVARO",
                }
            );
    }

    [Fact]
    public async Task AFeedThatSharesNothingWithItsLastRead_IsReportedAsAGap()
    {
        await using var services = Services();
        var collector = services.GetRequiredService<NordicNoticeCollector>();
        for (var read = 0; read < 4; read++)
            await collector.Collect(CancellationToken.None);
        _warnings.Messages.Should().NotContain(message => message.Contains("were missed"));

        _publisher.FeedChange = feed => Regex.Replace(feed, "view\\?id=b", "view?id=c");
        await collector.Collect(CancellationToken.None);

        _warnings
            .Messages.Should()
            .ContainSingle(message => message.Contains("were missed"))
            .Which.Should()
            .Contain("MainMarket");
    }

    [Fact]
    public async Task AnExtraAddress_IsReadOnceAndOnlyFromThePublishersHost()
    {
        const string elsewhere = "https://example.com/view?id=b1&lang=en";
        await using var services = Services(Address(Impero) + "&src=rss", elsewhere);
        _publisher.FeedChange = feed => feed.Replace(Impero, "c" + Impero[1..]);
        var collector = services.GetRequiredService<NordicNoticeCollector>();

        for (var read = 0; read < 4; read++)
            await collector.Collect(CancellationToken.None);

        _publisher.Pages.Should().ContainSingle(id => id == Impero);
        _publisher
            .Hosts.Should()
            .BeEquivalentTo("api.news.eu.nasdaq.com", "view.news.eu.nasdaq.com");
        _warnings.Messages.Should().ContainSingle(message => message.Contains(elsewhere));
        (await Keys(NordicNoticeArchive.PageSource)).Should().Contain(Address(Impero));
    }

    private static string Address(string id) =>
        $"https://view.news.eu.nasdaq.com/view?id={id}&lang=en";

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

    private sealed class Warnings : ILogger<NordicNoticeCollector>
    {
        public List<string> Messages { get; } = [];

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }

    // The recorded feeds and the recorded pages; a page nobody recorded is not found until the test says otherwise.
    private sealed class Publisher : HttpMessageHandler
    {
        private static readonly Dictionary<string, string> Recorded = new()
        {
            [Ovaro] = "notice.move-to-first-north.HEL.html",
            [Fastator] = "notice.move-to-first-north.STO.html",
            [FastatorInTheMainFeed] = "notice.move-to-first-north.STO.html",
            [Impero] = "notice.removal.CPH.html",
        };

        public Func<string, string> FeedChange { get; set; } = feed => feed;
        public bool AnswersEveryPage { get; set; }
        public List<string> Pages { get; } = [];
        public HashSet<string> Hosts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Hosts.Add(request.RequestUri.Host);
            var path = request.RequestUri.AbsolutePath;
            string body = null;
            if (path.StartsWith("/news/rss/", StringComparison.Ordinal))
                body = FeedChange(await Asset($"rss.{path["/news/rss/".Length..]}.xml"));
            else
            {
                var id = NasdaqNordicNoticeAddress.TryParse(request.RequestUri.AbsoluteUri).Id;
                Pages.Add(id);
                if (Recorded.TryGetValue(id, out var page) || AnswersEveryPage)
                    body = await Asset(page ?? Recorded[Impero]);
            }
            return new HttpResponseMessage(
                body == null ? HttpStatusCode.NotFound : HttpStatusCode.OK
            )
            {
                Content = new StringContent(body ?? ""),
                RequestMessage = request,
            };
        }

        private static Task<string> Asset(string name) =>
            File.ReadAllTextAsync(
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
