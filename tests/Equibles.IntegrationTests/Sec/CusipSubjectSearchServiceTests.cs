using System.Net;
using System.Text.Json.Nodes;
using System.Web;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Repositories;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

[Collection(ParadeDbCollection.Name)]
public class CusipSubjectSearchServiceTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Number = "000001100";
    private static readonly DateOnly Last = new(2024, 10, 1);

    private readonly SyntheticSecSearch _sec = new();
    private readonly SettableClock _clock = new() { Now = new(2026, 12, 23, 12, 0, 0, default) };
    private ISecFullTextSearchClient _search;
    private TimeSpan _interval = TimeSpan.Zero;
    private ServiceProvider _services;
    private Guid _issuerId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        _search = new SecEdgarClient(
            new HttpClient(_sec),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string>
                    {
                        ["Sec:ContactEmail"] = "test@example.com",
                        ["Sec:RateLimitPauseSeconds"] = "0",
                    }
                )
                .Build()
        );
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => fixture.CreateDbContext());
        services.AddScoped<BackfillStateRepository>();
        services.AddScoped<CusipHandoverCandidateRepository>();
        services.AddScoped<CusipSubjectReadRepository>();
        services.AddScoped<CusipSubjectFilingRepository>();
        services.AddScoped<ErrorRepository>();
        services.AddScoped<ErrorManager>();
        services.AddSingleton<ErrorReporter>();
        _services = services.BuildServiceProvider();

        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "CO", Name: "Company");
        _issuerId = issuer.Id;
        await using var context = fixture.CreateDbContext();
        context.Add(issuer);
        await context.SaveChangesAsync();
        await Offer(Number, Last);
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    [Fact]
    public async Task Read_AnswerOverTwoPages_StoresEveryFilingWithItsCiksInOrder()
    {
        for (var filing = 0; filing < 100; filing++)
            _sec.File(Number, Accession(filing), new(2020, 2, 10), "SC 13G", "320193", "102909");
        // The same filing once more, by another of its documents.
        _sec.File(Number, Accession(0), new(2020, 2, 10), "SC 13G", "320193", "102909");
        _sec.File(Number, Accession(100), new(2024, 11, 4), "SC 13D/A", "320193", "9", "1067983");

        await Read();

        var filings = await Filings();
        filings.Should().HaveCount(101);
        var last = filings.Single(row => row.AccessionNumber == Accession(100));
        last.Ciks.Should().Equal("320193", "9", "1067983");
        last.Form.Should().Be("SC 13D/A");
        last.FilingDate.Should().Be(new DateOnly(2024, 11, 4));
        var read = await State();
        read.Status.Should().Be(CusipSubjectReadStatus.Read);
        read.StatedTotal.Should().Be(102);
        read.ReadThrough.Should().Be(new DateOnly(2026, 12, 23));
        _sec.Requests.Should().HaveCount(2);
    }

    // A list that names an "/A" form makes SEC return amendments alone.
    [Fact]
    public async Task Read_AsksForTheRootFormsOnly()
    {
        await Read();

        var asked = HttpUtility.ParseQueryString(_sec.Requests.Single().Query);
        asked["forms"].Should().Be("SC 13D,SC 13G,SCHEDULE 13D,SCHEDULE 13G");
        asked["q"].Should().Be($"\"{Number}\"");
        (await State()).Status.Should().Be(CusipSubjectReadStatus.Read, "no filing is an answer");
    }

    [Theory]
    [InlineData("another filter in the echo")]
    [InlineData("another offset in the echo")]
    [InlineData("a short page")]
    [InlineData("timed out")]
    [InlineData("a failed shard")]
    [InlineData("a repeated hit")]
    [InlineData("a total of 10,000")]
    [InlineData("a total that is a floor")]
    [InlineData("a hit without its CIKs")]
    public async Task Read_AnswerIsNotWhole_StoresNoHitAndReadsTheNumberAgainLater(string defect)
    {
        for (var filing = 0; filing < 101; filing++)
            _sec.File(Number, Accession(filing), new(2020, 2, 10), "SC 13G", "320193", "102909");
        _sec.Alter = (answer, offset) =>
        {
            var hits = answer["hits"]!["hits"]!.AsArray();
            switch (defect)
            {
                case "another filter in the echo":
                    answer["query"]!["query"]!["bool"]!["filter"]!
                        .AsArray()
                        .Add(JsonNode.Parse("""{"terms":{"form":["SC 13G/A"]}}"""));
                    break;
                case "another offset in the echo" when offset > 0:
                    answer["query"]!["from"] = 0;
                    break;
                case "a short page" when offset > 0:
                    hits.Clear();
                    break;
                case "timed out":
                    answer["timed_out"] = true;
                    break;
                case "a failed shard":
                    answer["_shards"]!["failed"] = 1;
                    break;
                case "a repeated hit" when offset > 0:
                    hits[0]!["_id"] = $"{Accession(0)}:document0.htm";
                    break;
                case "a total of 10,000":
                    answer["hits"]!["total"]!["value"] = 10_000;
                    break;
                case "a total that is a floor":
                    answer["hits"]!["total"]!["relation"] = "gte";
                    break;
                case "a hit without its CIKs":
                    hits[0]!["_source"]!.AsObject().Remove("ciks");
                    break;
            }
        };

        await Read();

        (await Filings()).Should().BeEmpty();
        (await State()).Status.Should().Be(CusipSubjectReadStatus.Incomplete);
        (await State()).ReadThrough.Should().BeNull();
        var asked = _sec.Requests.Count;
        _sec.Alter = (_, _) => { };
        await Read();
        _sec.Requests.Should().HaveCount(asked, "a number is never read again at once");

        _clock.Now += TimeSpan.FromHours(6);
        await Read();
        (await Filings()).Should().HaveCount(101);
    }

    [Fact]
    public async Task Read_Refused_StopsThePassAndAsksNothingForAnHour()
    {
        await Offer("000002100", Last);
        _sec.Instead = () =>
            new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("Undeclared automated tool" + new string('x', 400)),
            };

        await Read();

        _sec.Requests.Should().ContainSingle("neither this number nor the next is asked again");
        await using (var context = fixture.CreateDbContext())
            (await context.Set<Equibles.Errors.Data.Models.Error>().SingleAsync())
                .RequestSummary.Should()
                .HaveLength(200)
                .And.StartWith("Undeclared automated tool");
        _sec.Instead = null;
        _clock.Now += TimeSpan.FromMinutes(59);
        await Read();
        _sec.Requests.Should().ContainSingle();

        _clock.Now += TimeSpan.FromMinutes(1);
        await Read();
        _sec.Requests.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(121, 400, 1)]
    [InlineData(120, 29, 1)]
    [InlineData(120, 30, 2)]
    public async Task Read_WholeReadMade_IsRepeatedOnlyWhileLaterFilingsCanCount(
        int daysAfterTheLast,
        int daysUntilTheNextPass,
        int requests
    )
    {
        _clock.Now = new(Last.AddDays(daysAfterTheLast), new TimeOnly(12, 0), TimeSpan.Zero);
        await Read();
        _clock.Now += TimeSpan.FromDays(daysUntilTheNextPass);

        await Read();

        _sec.Requests.Should().HaveCount(requests);
    }

    [Fact]
    public async Task Read_ClosedNumberTradesAgain_IsReadAgain()
    {
        await Read();
        await using (var context = fixture.CreateDbContext())
            await context
                .Set<CusipHandoverCandidate>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(row => row.LastSettledOn, new DateOnly(2026, 12, 1))
                );
        _clock.Now += TimeSpan.FromDays(30);

        await Read();

        _sec.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Read_LaterReadFails_KeepsWhatTheWholeOneFound()
    {
        _clock.Now = new(Last, new TimeOnly(12, 0), TimeSpan.Zero);
        _sec.File(Number, Accession(1), new(2020, 2, 10), "SC 13G", "320193", "102909");
        await Read();
        _clock.Now += TimeSpan.FromDays(30);
        _sec.Instead = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        await Read();

        (await Filings()).Should().ContainSingle();
        var read = await State();
        read.Status.Should().Be(CusipSubjectReadStatus.Failed);
        read.ReadThrough.Should().Be(Last);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_NumberClosedOrNotCommonStock_IsNotAskedFor(bool closed)
    {
        await using (var context = fixture.CreateDbContext())
        {
            var row = await context.Set<CusipHandoverCandidate>().SingleAsync();
            row.IsNotCommon = !closed;
            row.ClosedOn = closed ? Last : null;
            await context.SaveChangesAsync();
        }

        await Read();

        _sec.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Read_SearchKeepsFailing_StopsAfterFiveNumbersAndStartsWithTheOthersNextTime()
    {
        for (var number = 0; number < 7; number++)
            await Offer($"00001{number}100", Last);
        _sec.Instead = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);

        await Read();
        _sec.Requests.Should().HaveCount(5, "each number is asked once");

        _sec.Instead = null;
        await Read();
        _sec.Requests.Skip(5).Should().HaveCount(3).And.NotIntersectWith(_sec.Requests.Take(5));
    }

    [Fact]
    public async Task Read_MoreNumbersThanAPassMayAsk_LeavesTheRestForTheNext()
    {
        await using (var context = fixture.CreateDbContext())
        {
            context.AddRange(
                Enumerable.Range(0, 304).Select(number => Candidate($"A{number:D5}100", Last))
            );
            await context.SaveChangesAsync();
        }
        _search = Substitute.For<ISecFullTextSearchClient>();
        _search
            .SearchFilings(default, default, default)
            .ReturnsForAnyArgs(new SecFullTextSearchPage(0, []));

        await Read();
        _search.ReceivedCalls().Should().HaveCount(CusipSubjectSearchService.RequestsPerPass);

        await Read();
        _search.ReceivedCalls().Should().HaveCount(305);
    }

    [Fact]
    public async Task Read_KeepsTheIntervalBetweenTwoRequests()
    {
        await Offer("000002100", Last);
        var asked = new List<long>();
        _search = Substitute.For<ISecFullTextSearchClient>();
        _search
            .SearchFilings(default, default, default)
            .ReturnsForAnyArgs(_ =>
            {
                asked.Add(TimeProvider.System.GetTimestamp());
                return new SecFullTextSearchPage(0, []);
            });
        _interval = TimeSpan.FromMilliseconds(400);

        await Read();

        TimeProvider
            .System.GetElapsedTime(asked[0], asked[1])
            .Should()
            .BeGreaterThan(TimeSpan.FromMilliseconds(390));
    }

    private static string Accession(int filing) => $"0000102909-20-{filing:D6}";

    private CusipHandoverCandidate Candidate(string cusip, DateOnly last) =>
        new()
        {
            EquityIssuerId = _issuerId,
            Cusip = cusip,
            Symbol = "CO",
            FirstSettledOn = new(2018, 1, 2),
            LastSettledOn = last,
        };

    private async Task Offer(string cusip, DateOnly last)
    {
        await using var context = fixture.CreateDbContext();
        context.Add(Candidate(cusip, last));
        await context.SaveChangesAsync();
    }

    private Task Read() =>
        new PacedSearch(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _search,
            _services.GetRequiredService<ErrorReporter>(),
            _clock,
            _services.GetRequiredService<ILogger<CusipSubjectSearchService>>(),
            _interval
        ).Read(CancellationToken.None);

    private async Task<List<CusipSubjectFiling>> Filings()
    {
        await using var context = fixture.CreateDbContext();
        return await context.Set<CusipSubjectFiling>().AsNoTracking().ToListAsync();
    }

    private async Task<CusipSubjectRead> State()
    {
        await using var context = fixture.CreateDbContext();
        return await context.Set<CusipSubjectRead>().AsNoTracking().SingleAsync();
    }

    private sealed class PacedSearch(
        IServiceScopeFactory scopeFactory,
        ISecFullTextSearchClient search,
        ErrorReporter errorReporter,
        TimeProvider timeProvider,
        ILogger<CusipSubjectSearchService> logger,
        TimeSpan interval
    ) : CusipSubjectSearchService(scopeFactory, search, errorReporter, timeProvider, logger)
    {
        protected override TimeSpan RequestInterval => interval;
    }

    // Only the date is set; delays and timestamps stay real.
    private sealed class SettableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
