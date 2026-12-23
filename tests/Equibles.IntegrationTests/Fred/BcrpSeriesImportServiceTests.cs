using System.Net;
using System.Text.RegularExpressions;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService;
using Equibles.Fred.HostedService.Bcrp;
using Equibles.Fred.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

/// <summary>
/// The BCRP's answers as served on 2026-12-11: gold's first days in January 1997 and silver's newest days, whose last two
/// the bank had not filled in yet. A series' history is read once, then only its recent weeks. Gold's December 2026
/// answer was recorded on 2026-12-23, after the bank had renamed the series.
/// </summary>
public class BcrpSeriesImportServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly FredSeriesRepository _seriesRepo;
    private readonly FredObservationRepository _observationRepo;
    private readonly BcrpSeriesImportService _sut;
    private readonly List<Uri> _requested = [];
    private readonly FixedTime _time = new(Now);
    private readonly ILogger<BcrpSeriesImportService> _logger = Substitute.For<
        ILogger<BcrpSeriesImportService>
    >();

    // Recorded before the bank renamed the series, so it is served under the name the bank gives it now.
    private string _gold = Fixture("bcrp-gold-1997-01.json")
        .Replace("Oro (Londres,", "Oro (LBMA,", StringComparison.Ordinal);
    private string _silver = Fixture("bcrp-silver-2026-12.json");

    public BcrpSeriesImportServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(new FredModuleConfiguration());
        _seriesRepo = new FredSeriesRepository(_dbContext);
        _observationRepo = new FredObservationRepository(_dbContext);
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory
            .CreateClient(BcrpSeriesImportService.ClientName)
            .Returns(_ => new HttpClient(new AddressHandler(Answer)));
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(FredSeriesRepository), _seriesRepo),
            (typeof(FredObservationRepository), _observationRepo)
        );
        var errorReporter = Substitute.For<ErrorReporter>(
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<ILogger<ErrorReporter>>()
        );
        _sut = new BcrpSeriesImportService(
            scopeFactory,
            httpFactory,
            _logger,
            errorReporter,
            _time
        );
    }

    public void Dispose() => _dbContext.Dispose();

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", name));

    private string Answer(Uri uri)
    {
        _requested.Add(uri);
        return uri.AbsolutePath.Contains($"/{BcrpSeries.GoldCode}/", StringComparison.Ordinal)
            ? _gold
            : _silver;
    }

    private Task<List<FredObservation>> Observations(string seriesId) =>
        _observationRepo
            .GetAll()
            .Where(o => o.FredSeries.SeriesId == seriesId)
            .OrderBy(o => o.Date)
            .ToListAsync(CancellationToken.None);

    [Fact]
    public async Task Import_DescribesEachSeriesAsTheBankDoes()
    {
        await _sut.Import(CancellationToken.None);

        var gold = await _seriesRepo.GetBySeriesId(BcrpSeries.Gold).SingleAsync();
        gold.Title.Should().Be("International Quotations: Gold (London)");
        gold.Units.Should().Be("US Dollars per Troy Ounce");
        gold.Source.Should().Be(IndicatorSource.Bcrp);
        gold.SourceKey.Should().Be("PD04704XD");
        gold.Category.Should().Be(FredSeriesCategory.Commodities);
        gold.Frequency.Should().Be("D");
        gold.SourceUrl.Should()
            .Be(
                "https://estadisticas.bcrp.gob.pe/estadisticas/series/diarias/resultados/PD04704XD/html"
            );
        var silver = await _seriesRepo.GetBySeriesId(BcrpSeries.Silver).SingleAsync();
        silver.Title.Should().Be("International Quotations: Silver");
        silver.Units.Should().Be("US Dollars per Troy Ounce");
    }

    // The days before the first value are left out; the newest days the bank has not filled in are kept empty.
    [Fact]
    public async Task Import_ReadsTheWholeHistoryFromTheFirstValue()
    {
        await _sut.Import(CancellationToken.None);

        var gold = await Observations(BcrpSeries.Gold);
        gold.Select(o => (o.Date, o.Value))
            .Should()
            .Equal(
                (new DateOnly(1997, 1, 2), 366.1m),
                (new DateOnly(1997, 1, 3), 362.4m),
                (new DateOnly(1997, 1, 6), 357.7m)
            );
        var silver = await Observations(BcrpSeries.Silver);
        silver.Should().HaveCount(10);
        silver.TakeLast(2).Should().OnlyContain(o => o.Value == null);
        var silverSeries = await _seriesRepo.GetBySeriesId(BcrpSeries.Silver).SingleAsync();
        silverSeries.ObservationStart.Should().Be(new DateOnly(2026, 11, 30));
        silverSeries.ObservationEnd.Should().Be(new DateOnly(2026, 12, 9));
        silverSeries.Discontinued.Should().BeFalse();
        _requested
            .Should()
            .Contain(
                new Uri(
                    "https://estadisticas.bcrp.gob.pe/estadisticas/series/api/PD04702XD/json/1997-01-01/2026-12-11/ing"
                )
            );
    }

    // Gold's newest value is from 1997 in this answer, so it reads as a stopped series.
    [Fact]
    public async Task Import_MarksASeriesWithoutRecentValuesDiscontinued()
    {
        await _sut.Import(CancellationToken.None);

        (await _seriesRepo.GetBySeriesId(BcrpSeries.Gold).SingleAsync())
            .Discontinued.Should()
            .BeTrue();
    }

    [Fact]
    public async Task Import_ThenReadsOnlyTheRecentWeeks_AndFillsADayTheBankFilledIn()
    {
        await _sut.Import(CancellationToken.None);
        _requested.Clear();
        var filled = _silver.IndexOf("n.d.", StringComparison.Ordinal);
        _silver = _silver[..filled] + "47.5" + _silver[(filled + "n.d.".Length)..];

        await _sut.Import(CancellationToken.None);

        _requested
            .Should()
            .Contain(
                new Uri(
                    "https://estadisticas.bcrp.gob.pe/estadisticas/series/api/PD04702XD/json/2026-11-08/2026-12-11/ing"
                )
            );
        var silver = await Observations(BcrpSeries.Silver);
        silver.Should().HaveCount(10);
        silver.Single(o => o.Date == new DateOnly(2026, 12, 10)).Value.Should().Be(47.5m);
        (await _seriesRepo.GetBySeriesId(BcrpSeries.Silver).SingleAsync())
            .ObservationEnd.Should()
            .Be(new DateOnly(2026, 12, 10));
    }

    [Fact]
    public async Task Import_RepeatedChangesNothing()
    {
        await _sut.Import(CancellationToken.None);
        var before = (await Observations(BcrpSeries.Silver))
            .Select(o => (o.Date, o.Value))
            .ToList();

        await _sut.Import(CancellationToken.None);

        (await Observations(BcrpSeries.Silver))
            .Select(o => (o.Date, o.Value))
            .Should()
            .Equal(before);
        (await Observations(BcrpSeries.Gold)).Should().HaveCount(3);
    }

    // A value the bank withdraws empties its day, and the series' last day moves back to the one still holding a value.
    [Fact]
    public async Task Import_AWithdrawnValueEmptiesItsDay()
    {
        await _sut.Import(CancellationToken.None);
        _silver = _silver.Replace("\"47.0056\"", "\"n.d.\"", StringComparison.Ordinal);

        await _sut.Import(CancellationToken.None);

        (await Observations(BcrpSeries.Silver))
            .Single(o => o.Date == new DateOnly(2026, 12, 9))
            .Value.Should()
            .BeNull();
        (await _seriesRepo.GetBySeriesId(BcrpSeries.Silver).SingleAsync())
            .ObservationEnd.Should()
            .Be(new DateOnly(2026, 12, 8));
    }

    // Silver's answer under gold's code is another series: nothing is stored under gold's id, and silver still imports.
    [Fact]
    public async Task Import_RefusesAnAnswerAboutAnotherSeries()
    {
        _gold = _silver;

        await _sut.Import(CancellationToken.None);

        (await Observations(BcrpSeries.Gold)).Should().BeEmpty();
        (await Observations(BcrpSeries.Silver)).Should().HaveCount(10);
    }

    // Two series in one answer cannot be told apart by the code asked, so the answer is refused.
    [Fact]
    public async Task Import_RefusesAnAnswerHoldingTwoSeries()
    {
        _gold = Fixture("bcrp-silver-gold-2025-09.json");

        await _sut.Import(CancellationToken.None);

        (await Observations(BcrpSeries.Gold)).Should().BeEmpty();
    }

    // The bank's own answer, on a database that holds nothing to compare it with.
    [Fact]
    public async Task Import_FirstReadsGoldUnderTheNameTheBankGivesIt()
    {
        _time.Now = AfterRename;
        _gold = Fixture("bcrp-gold-2026-12.json");

        await _sut.Import(CancellationToken.None);

        (await Observations(BcrpSeries.Gold)).Should().HaveCount(17);
    }

    // Stored until 17 December, with the 15th still carrying the 14th's value the bank first stated for it.
    [Fact]
    public async Task Import_KeepsImportingASeriesTheBankRenames()
    {
        _time.Now = AfterRename;
        await HoldGold(point =>
            point.Date == new DateOnly(2026, 12, 15) ? point with { Value = 3665.16m } : point
        );
        _gold = RenamedGold();

        await _sut.Import(CancellationToken.None);

        var gold = await Observations(BcrpSeries.Gold);
        gold.Should().HaveCount(17);
        gold.Single(o => o.Date == new DateOnly(2026, 12, 15)).Value.Should().Be(3701.85m);
        gold.Single(o => o.Date == new DateOnly(2026, 12, 18)).Value.Should().Be(3657.58m);
        (await _seriesRepo.GetBySeriesId(BcrpSeries.Gold).SingleAsync())
            .ObservationEnd.Should()
            .Be(new DateOnly(2026, 12, 18));
        _logger
            .ReceivedCalls()
            .Select(call => call.GetArguments())
            .Where(arguments => arguments[0] is LogLevel.Warning)
            .Select(arguments => arguments[2]!.ToString())
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("Oro (LBMA,")
            .And.Contain("Oro (LBMA PM,");
    }

    [Fact]
    public async Task Import_RefusesAnotherSeriesOverTheStoredDays()
    {
        await HoldGold();
        _gold = _silver;

        await ImportLeavesGoldAsItIs();
    }

    // Half the days repeat the stored values: too many to be chance, too few to be the same series.
    [Fact]
    public async Task Import_RefusesAnUnknownNameWhenTooManyValuesDiffer()
    {
        _time.Now = AfterRename;
        await HoldGold(point =>
            point.Date.Day % 2 == 0 ? point with { Value = point.Value + 1 } : point
        );
        _gold = RenamedGold();

        await ImportLeavesGoldAsItIs();
    }

    [Fact]
    public async Task Import_RefusesAnUnknownNameWhenTooFewDaysAreStored()
    {
        _time.Now = AfterRename;
        await HoldGold(point => point.Date < new DateOnly(2026, 12, 14) ? null : point);
        _gold = RenamedGold();

        await ImportLeavesGoldAsItIs();
    }

    // Two series that stand still at one value agree on every day without being the same.
    [Fact]
    public async Task Import_RefusesAnUnknownNameWhenTheValuesNeverMove()
    {
        _time.Now = AfterRename;
        await HoldGold(point => point with { Value = 3700m });
        _gold = Regex.Replace(RenamedGold(), @"\[""[\d.]+""\]", @"[""3700""]");

        await ImportLeavesGoldAsItIs();
    }

    private static readonly DateTimeOffset AfterRename = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    // The recorded answer under a name no registered series carries, as the next rename will read.
    private static string RenamedGold() =>
        Fixture("bcrp-gold-2026-12.json")
            .Replace("Oro (LBMA,", "Oro (LBMA PM,", StringComparison.Ordinal);

    // Stores the recorded answer's days until 17 December, each as `held` leaves it, or not at all when it gives none.
    private async Task HoldGold(Func<IndicatorPoint, IndicatorPoint> held = null)
    {
        var points = BcrpSeriesSources
            .Parse(Fixture("bcrp-gold-2026-12.json"), new DateOnly(2026, 12, 23))
            .Single()
            .Points.Where(point => point.Date <= new DateOnly(2026, 12, 17))
            .Select(held ?? (point => point))
            .Where(point => point != null)
            .ToList();
        var series = _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = BcrpSeries.Gold,
                Title = "Gold",
                ObservationStart = points[0].Date,
                ObservationEnd = points[^1].Date,
            }
        );
        foreach (var point in points)
        {
            _observationRepo.Add(
                new FredObservation
                {
                    FredSeries = series,
                    FredSeriesId = series.Id,
                    Date = point.Date,
                    Value = point.Value,
                }
            );
        }
        await _seriesRepo.SaveChanges();
    }

    private async Task ImportLeavesGoldAsItIs()
    {
        var before = (await Observations(BcrpSeries.Gold)).Select(o => (o.Date, o.Value)).ToList();

        await _sut.Import(CancellationToken.None);

        (await Observations(BcrpSeries.Gold)).Select(o => (o.Date, o.Value)).Should().Equal(before);
        (await Observations(BcrpSeries.Silver)).Should().HaveCount(10);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AddressHandler(Func<Uri, string> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    // The bank serves its JSON as text/html.
                    Content = new StringContent(
                        body(request.RequestUri!),
                        System.Text.Encoding.UTF8,
                        "text/html"
                    ),
                }
            );
    }
}
