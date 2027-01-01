using System.Text;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.HostedService.UsSchedules;
using Equibles.Fred.Repositories;
using Equibles.Integrations.Fred.Contracts;
using Equibles.Integrations.Fred.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

/// <summary>
/// The US calendar merged from the agencies' own schedules, FRED's calendar and the budget office's
/// yearly file, all as recorded on 2026-12-22, when FRED listed no date of 2027.
/// </summary>
public class UsReleaseCalendarImportTests : IDisposable
{
    private const string BeaHost = "apps.bea.gov";
    private const string CensusHost = "www.census.gov";
    private const string FederalReserveHost = "www.federalreserve.gov";

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly FredReleaseRepository _releaseRepo;
    private readonly FredReleaseDateRepository _dateRepo;
    private readonly IFredClient _fredClient = Substitute.For<IFredClient>();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 22, 21, 0, 0, TimeSpan.Zero));
    private readonly Dictionary<string, byte[]> _bodies = new()
    {
        [BeaHost] = Fixture("bea-2026-12-22.json"),
        ["www.bea.gov"] = UsScheduleHttp.BeaCalendar(),
        [CensusHost] = Fixture("census-2026-12-22.html"),
        [FederalReserveHost] = Fixture("federal-reserve-2026-12-22.json"),
        ["fomc"] = Fixture("fomc-2026-12-22.html"),
        ["index"] = Fixture("budget-office-index-2026-12-22.html"),
        ["2026"] = Fixture("budget-office-2026.pdf"),
        ["2027"] = Fixture("budget-office-2027.pdf"),
    };
    private readonly Dictionary<int, string[]> _fred = [];
    private readonly HashSet<int> _fredFails = [];
    private readonly FredReleaseCalendarImportService _sut;

    public UsReleaseCalendarImportTests()
    {
        _dbContext = TestDbContextFactory.Create(new FredModuleConfiguration());
        _releaseRepo = new FredReleaseRepository(_dbContext);
        _dateRepo = new FredReleaseDateRepository(_dbContext);
        _fredClient
            .GetReleaseDates(Arg.Any<int>(), Arg.Any<DateOnly?>())
            .Returns(call =>
                _fredFails.Contains(call.Arg<int>())
                    ? throw new HttpRequestException("FRED 504")
                    : Task.FromResult(
                        _fred
                            .GetValueOrDefault(call.Arg<int>(), [])
                            .Select(date => new FredReleaseDateRecord { Date = date })
                            .ToList()
                    )
            );
        // The history backfill has its own tests; here FRED holds no older dates.
        _fredClient
            .GetReleaseDates(Arg.Any<int>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), false)
            .Returns(_ => Task.FromResult(new List<FredReleaseDateRecord>()));
        var errorReporter = Substitute.For<ErrorReporter>(
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<ILogger<ErrorReporter>>()
        );
        _sut = new FredReleaseCalendarImportService(
            ServiceScopeSubstitute.Create(
                (typeof(FredSeriesRepository), new FredSeriesRepository(_dbContext)),
                (typeof(FredReleaseRepository), _releaseRepo),
                (typeof(FredReleaseDateRepository), _dateRepo)
            ),
            Substitute.For<ILogger<FredReleaseCalendarImportService>>(),
            _fredClient,
            new UsReleaseScheduleReader(
                [
                    new BeaReleaseSchedule(),
                    new CensusReleaseSchedule(),
                    new FederalReserveReleaseSchedule(),
                    new FomcMeetingSchedule(),
                ],
                UsScheduleHttp.Factory(Body),
                Substitute.For<ILogger<UsReleaseScheduleReader>>(),
                errorReporter
            ),
            errorReporter,
            _clock
        );
    }

    public void Dispose() => _dbContext.Dispose();

    private static byte[] Fixture(string name) =>
        File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", $"us-schedule-{name}")
        );

    private byte[] Body(Uri address)
    {
        var key = address.AbsolutePath switch
        {
            var path when path.EndsWith("FY2027-PFEI.pdf", StringComparison.Ordinal) => "2027",
            var path when path.EndsWith("cy2026.pdf", StringComparison.Ordinal) => "2026",
            "/monetarypolicy/fomccalendars.htm" => "fomc",
            _ when address.Host == "www.whitehouse.gov" => "index",
            _ => address.Host,
        };
        return _bodies[key];
    }

    private async Task<FredRelease> Track(int releaseId, string name, params string[] stored)
    {
        var release = new FredRelease { ReleaseId = releaseId, Name = name };
        _releaseRepo.Add(release);
        await _releaseRepo.SaveChanges();
        _dateRepo.AddRange(
            stored.Select(date => new FredReleaseDate
            {
                FredReleaseId = release.Id,
                Date = DateOnly.Parse(date),
            })
        );
        await _dateRepo.SaveChanges();
        return release;
    }

    private Task Import() => _sut.Import(CancellationToken.None);

    private List<string> Stored(
        FredRelease release,
        string from = "2000-01-01",
        string to = "2027-03-31"
    ) =>
        _dateRepo
            .GetAll()
            .Where(date =>
                date.FredReleaseId == release.Id
                && date.Date >= DateOnly.Parse(from)
                && date.Date <= DateOnly.Parse(to)
            )
            .Select(date => date.Date)
            .Order()
            .AsEnumerable()
            .Select(date => date.ToString("yyyy-MM-dd"))
            .ToList();

    [Fact]
    public async Task Import_FredEndsWithTheYear_TheFirstQuarterComesFromTheOtherPublishers()
    {
        var retail = await Track(9, "Advance Monthly Sales for Retail and Food Services");
        var cpi = await Track(10, "Consumer Price Index");
        var production = await Track(13, "G.17 Industrial Production and Capacity Utilization");
        var ppi = await Track(46, "Producer Price Index");
        var jobs = await Track(50, "Employment Situation");
        var gdp = await Track(53, "Gross Domestic Product");
        _fred[10] = ["2026-12-10"];
        _fred[53] = ["2026-12-23"];

        await Import();

        Stored(retail).Should().Equal("2027-01-15", "2027-02-17", "2027-03-16");
        Stored(cpi).Should().Equal("2026-12-10", "2027-01-13", "2027-02-11", "2027-03-10");
        Stored(production).Should().Equal("2027-01-15", "2027-02-17", "2027-03-15");
        Stored(ppi).Should().Equal("2027-01-14", "2027-02-12", "2027-03-12");
        Stored(jobs).Should().Equal("2027-01-08", "2027-02-05", "2027-03-05");
        Stored(gdp).Should().Equal("2026-12-23", "2027-01-28", "2027-02-25", "2027-03-31");
        // The month the Federal Reserve's calendar leaves out comes from the yearly file.
        Stored(production, "2027-09-01", "2027-09-30").Should().Equal("2027-09-16");
    }

    // The Census page already shows 2027 alone, so it says nothing about the days left in December.
    [Fact]
    public async Task Import_CensusShowsNextYearOnly_DecemberIsKept()
    {
        var durables = await Track(95, "Manufacturers' Orders (M3) Survey", "2026-12-23");
        var construction = await Track(27, "New Residential Construction", "2026-12-23");
        _fred[95] = ["2026-12-03", "2026-12-23"];

        await Import();

        Stored(durables, to: "2027-01-31")
            .Should()
            .Equal("2026-12-03", "2026-12-23", "2027-01-07", "2027-01-27");
        Stored(construction, to: "2027-01-31").Should().Equal("2026-12-23", "2027-01-20");
    }

    [Fact]
    public async Task Import_SecondPass_ChangesNothing()
    {
        var releases = new[]
        {
            await Track(10, "Consumer Price Index"),
            await Track(18, "H.15 Selected Interest Rates"),
            await Track(95, "Manufacturers' Orders (M3) Survey"),
        };
        _fred[18] = ["2026-12-21", "2026-12-22", "2026-12-23"];
        await Import();
        var first = _dateRepo.GetAll().Select(date => date.Id).ToHashSet();

        await Import();

        first.Should().NotBeEmpty();
        releases
            .Should()
            .OnlyContain(release => Stored(release, "2000-01-01", "2027-12-31").Count > 0);
        _dateRepo.GetAll().Select(date => date.Id).ToHashSet().Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task Import_AnAgencyMovesADate_TheNewDateReplacesTheOldOne()
    {
        var gdp = await Track(53, "Gross Domestic Product");
        await Import();
        var original = _dateRepo
            .GetAll()
            .Single(row => row.FredReleaseId == gdp.Id && row.Date == new DateOnly(2027, 1, 28));
        original.ReferencePeriod.Should().Be("fourth quarter 2026");
        original.ReleaseStage.Should().Be("advance");
        _bodies[BeaHost] = Encoding.UTF8.GetBytes(
            Encoding
                .UTF8.GetString(_bodies[BeaHost])
                .Replace("2027-01-28T13:30:00+00:00", "2027-02-04T13:30:00+00:00")
        );

        await Import();

        Stored(gdp, "2027-01-01").Should().Equal("2027-02-04", "2027-02-25", "2027-03-31");
        var replacement = _dateRepo
            .GetAll()
            .Single(row => row.FredReleaseId == gdp.Id && row.Date == new DateOnly(2027, 2, 4));
        replacement.ReferencePeriod.Should().BeNull();
        replacement.ReleaseStage.Should().BeNull();

        _bodies["www.bea.gov"] = Encoding.UTF8.GetBytes(
            Encoding
                .UTF8.GetString(_bodies["www.bea.gov"])
                .Replace("20270128T133000Z", "20270204T133000Z")
        );
        await Import();

        replacement.ReferencePeriod.Should().Be("fourth quarter 2026");
        replacement.ReleaseStage.Should().Be("advance");
    }

    // FRED outranks the yearly file, which is never revised.
    [Fact]
    public async Task Import_FredListsAnotherDayThanTheYearlyFile_FredIsFollowed()
    {
        var jobs = await Track(50, "Employment Situation", "2027-01-08");
        _fred[50] = ["2027-01-15"];

        await Import();

        Stored(jobs).Should().Equal("2027-01-15", "2027-02-05", "2027-03-05");
    }

    // FRED still lists the old day here; without the agency's answer nothing can be judged.
    [Theory]
    [InlineData(null)]
    [InlineData("<html>Request rejected</html>")]
    public async Task Import_AnAgencyThatCannotBeRead_LeavesItsReleasesAsTheyAre(string body)
    {
        var gdp = await Track(53, "Gross Domestic Product", "2026-12-23", "2027-02-04");
        var retail = await Track(9, "Advance Monthly Sales for Retail and Food Services");
        var cpi = await Track(10, "Consumer Price Index", "2027-01-13");
        _fred[53] = ["2027-01-28", "2027-02-25"];
        _bodies[BeaHost] = body is null ? null : Encoding.UTF8.GetBytes(body);

        await Import();

        Stored(gdp).Should().Equal("2026-12-23", "2027-02-04");
        Stored(retail).Should().HaveCount(3, "another agency's releases go on");
        Stored(cpi).Should().Equal(["2027-01-13"], "the yearly file cannot be checked this cycle");
    }

    // The PDF reader opens a damaged file and fails with its own unrelated types while it reads the
    // pages; that must cost the yearly file alone.
    [Fact]
    public async Task Import_ADamagedYearlyFile_CostsNoOtherPublisher()
    {
        var gdp = await Track(53, "Gross Domestic Product");
        var jobs = await Track(50, "Employment Situation", "2027-01-08");
        _bodies["2027"] = Damaged(_bodies["2027"]);
        var read = () => BudgetOfficeSchedule.ParseRows(_bodies["2027"], 2027);
        read.Should().Throw<Exception>().Which.Should().NotBeOfType<InvalidDataException>();

        await Import();

        Stored(gdp).Should().Equal("2026-12-23", "2027-01-28", "2027-02-25", "2027-03-31");
        Stored(jobs).Should().Equal("2027-01-08");
    }

    private static byte[] Damaged(byte[] pdf)
    {
        var damaged = (byte[])pdf.Clone();
        var random = new Random(24);
        for (var i = 0; i < 200; i++)
            damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
        return damaged;
    }

    [Fact]
    public async Task Import_FredFailsForARelease_TheYearlyFileDoesNotStandInForIt()
    {
        var jobs = await Track(50, "Employment Situation", "2027-01-15");
        var gdp = await Track(53, "Gross Domestic Product");
        _fredFails.UnionWith([50, 53]);

        await Import();

        Stored(jobs).Should().Equal("2027-01-15");
        Stored(gdp).Should().Equal("2026-12-23", "2027-01-28", "2027-02-25", "2027-03-31");
    }

    // One date on a Saturday used to read as a daily fill and cost a release its whole history.
    [Fact]
    public async Task Import_ASingleWeekendDate_KeepsTheReleaseAndItsHistory()
    {
        var bulletin = await Track(80, "Treasury Bulletin", "2026-06-01", "2026-12-01");
        _fred[80] = ["2026-12-01", "2027-01-02"];

        await Import();

        Stored(bulletin).Should().Equal("2026-06-01", "2026-12-01", "2027-01-02");
    }

    // FRED fills every day of the target range it carries forward. The Committee's own days stand
    // in their place, past ones too, and stored fills go.
    [Fact]
    public async Task Import_TheFomc_IsDatedByItsDecisionsAndNotByFredsFills()
    {
        var fomc = await Track(
            101,
            "FOMC Press Release",
            "2020-12-16",
            "2026-10-28",
            "2026-12-01",
            "2026-12-09",
            "2026-12-21",
            "2026-12-24"
        );
        _fred[101] = Enumerable
            .Range(1, 31)
            .Select(day => new DateOnly(2026, 12, day).ToString("yyyy-MM-dd"))
            .ToArray();

        await Import();

        Stored(fomc, "2026-10-01", "2027-12-31")
            .Should()
            .Equal(
                "2026-10-28",
                "2026-12-09",
                "2027-01-27",
                "2027-03-17",
                "2027-04-28",
                "2027-06-09",
                "2027-07-28",
                "2027-09-15",
                "2027-11-17"
            );
        Stored(fomc, to: "2021-02-28").Should().Equal("2020-12-16", "2021-01-27");
        var all = _dateRepo.GetAll().Select(date => date.Id).ToHashSet();
        all.Should().HaveCount(56);

        await Import();

        _dateRepo.GetAll().Select(date => date.Id).ToHashSet().Should().BeEquivalentTo(all);
    }

    // The page then still ends with the year before. FRED's fills must not pose as meetings, and the
    // last known one has to stay, since the calendar names it as where the schedule ends.
    [Fact]
    public async Task Import_OnTheFirstDayOfAYearTheFomcHasNotPublished_EndsWithTheLastKnownDecision()
    {
        var fomc = await Track(101, "FOMC Press Release");
        await Import();
        _clock.Now = new DateTimeOffset(2028, 1, 1, 12, 0, 0, TimeSpan.Zero);
        _fred[101] = Enumerable
            .Range(0, 39)
            .Select(day => new DateOnly(2027, 12, 24).AddDays(day).ToString("yyyy-MM-dd"))
            .ToArray();

        await Import();

        Stored(fomc, "2027-09-01", "2028-12-31").Should().Equal("2027-09-15", "2027-11-17");
    }

    [Fact]
    public async Task Import_TheFomcsPageCannotBeRead_KeepsItsDatesAndReadsTheOthers()
    {
        var fomc = await Track(101, "FOMC Press Release", "2026-12-09", "2027-01-27");
        var money = await Track(21, "H.6 Money Stock Measures");
        _fred[101] = ["2026-12-19", "2026-12-20", "2026-12-21"];
        _bodies["fomc"] = null;

        await Import();

        Stored(fomc).Should().Equal("2026-12-09", "2027-01-27");
        Stored(money).Should().NotBeEmpty();
    }

    // Early in a month FRED's current month can hold no weekend yet to tell a fill by.
    [Fact]
    public async Task Import_EarlyInAMonth_StillAsksForAWholeWeekend()
    {
        await Track(101, "FOMC Press Release");
        _clock.Now = new DateTimeOffset(2026, 12, 2, 21, 0, 0, TimeSpan.Zero);

        await Import();

        await _fredClient.Received(1).GetReleaseDates(101, new DateOnly(2026, 11, 24));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
