using System.Net;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Configuration;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.HostedService.UsSchedules;
using Equibles.Fred.Repositories;
using Equibles.Integrations.Fred;
using Equibles.Integrations.Fred.Contracts;
using Equibles.Integrations.Fred.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

/// <summary>
/// The release-calendar importer has two jobs: link every stored series to its
/// FRED release (creating the release once, even when several series share it)
/// and persist the scheduled/realized dates of tracked releases only. Pin both,
/// plus the dedup against already-stored dates — re-inserting would violate the
/// (release, date) unique index on every cycle after the first.
/// </summary>
public class FredReleaseCalendarImportServiceTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly FredSeriesRepository _seriesRepo;
    private readonly FredReleaseRepository _releaseRepo;
    private readonly FredReleaseDateRepository _dateRepo;
    private readonly IFredClient _fredClient;
    private readonly FredReleaseCalendarImportService _sut;

    public FredReleaseCalendarImportServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(new FredModuleConfiguration());
        _seriesRepo = new FredSeriesRepository(_dbContext);
        _releaseRepo = new FredReleaseRepository(_dbContext);
        _dateRepo = new FredReleaseDateRepository(_dbContext);
        _fredClient = Substitute.For<IFredClient>();
        _fredClient
            .GetReleaseDates(
                Arg.Any<int>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<DateOnly?>(),
                Arg.Any<bool>()
            )
            .Returns(_ => Task.FromResult(new List<FredReleaseDateRecord>()));
        _sut = Sut();
    }

    private FredReleaseCalendarImportService Sut(
        TimeProvider clock = null,
        DateTime? historyStart = null
    )
    {
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(FredSeriesRepository), _seriesRepo),
            (typeof(FredReleaseRepository), _releaseRepo),
            (typeof(FredReleaseDateRepository), _dateRepo)
        );
        var errorReporter = Substitute.For<ErrorReporter>(
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<ILogger<ErrorReporter>>()
        );
        return new FredReleaseCalendarImportService(
            scopeFactory,
            Substitute.For<ILogger<FredReleaseCalendarImportService>>(),
            _fredClient,
            // FRED alone; UsReleaseCalendarImportTests covers the other publishers.
            new UsReleaseScheduleReader(
                [],
                UsScheduleHttp.Factory(_ => null),
                Substitute.For<ILogger<UsReleaseScheduleReader>>(),
                errorReporter
            ),
            errorReporter,
            clock,
            Options.Create(new FredScraperOptions { HistoryStart = historyStart })
        );
    }

    public void Dispose() => _dbContext.Dispose();

    // The importer fetches dates per tracked release (the global feed 504s under
    // paging); the substitute answers each per-release call with the matching
    // subset, mirroring the real endpoint's release_id scoping.
    private void SetupReleaseDates(params FredReleaseDateRecord[] records)
    {
        _fredClient
            .GetReleaseDates(Arg.Any<int>(), Arg.Any<DateOnly?>())
            .Returns(ci =>
                Task.FromResult(records.Where(r => r.ReleaseId == ci.Arg<int>()).ToList())
            );
    }

    // FRED knows no such release: asking would fail, and re-stamping would reset its curated tier to Low.
    [Fact]
    public async Task Import_ACanadianRelease_IsLeftToItsOwnImporter()
    {
        var bank = new FredRelease
        {
            CountryCode = "CA",
            Source = IndicatorSource.BankOfCanada,
            SourceKey = "Interest rate announcement",
            Name = "Interest rate announcement",
            Importance = FredReleaseImportance.High,
        };
        _releaseRepo.Add(bank);
        await _releaseRepo.SaveChanges();

        await _sut.Import(CancellationToken.None);

        bank.Importance.Should().Be(FredReleaseImportance.High);
        await _fredClient.DidNotReceive().GetReleaseDates(Arg.Any<int>(), Arg.Any<DateOnly?>());
    }

    [Fact]
    public async Task Import_TwoSeriesSharingARelease_CreatesOneReleaseAndKeepsOnlyTrackedDates()
    {
        _seriesRepo.Add(new FredSeries { SeriesId = "CPIAUCSL", Title = "CPI All Items" });
        _seriesRepo.Add(new FredSeries { SeriesId = "CPILFESL", Title = "CPI Core" });
        await _seriesRepo.SaveChanges();

        var cpiRelease = new FredReleaseRecord
        {
            Id = 10,
            Name = "Consumer Price Index",
            PressRelease = true,
            Link = "http://www.bls.gov/cpi/",
        };
        _fredClient.GetSeriesRelease("CPIAUCSL").Returns(Task.FromResult(cpiRelease));
        _fredClient.GetSeriesRelease("CPILFESL").Returns(Task.FromResult(cpiRelease));
        SetupReleaseDates(
            new FredReleaseDateRecord
            {
                ReleaseId = 10,
                ReleaseName = "Consumer Price Index",
                Date = "2026-06-11",
            },
            new FredReleaseDateRecord
            {
                ReleaseId = 10,
                ReleaseName = "Consumer Price Index",
                Date = "2026-07-14",
            },
            // Untracked release — no series of ours links to it, so the importer
            // must never even request it.
            new FredReleaseDateRecord
            {
                ReleaseId = 99,
                ReleaseName = "Some Other Release",
                Date = "2026-06-12",
            },
            // Malformed date — must be skipped, not crash the cycle.
            new FredReleaseDateRecord
            {
                ReleaseId = 10,
                ReleaseName = "Consumer Price Index",
                Date = "not-a-date",
            }
        );

        await _sut.Import(CancellationToken.None);

        // Per-release fetching only ever requests tracked releases.
        await _fredClient.Received(1).GetReleaseDates(10, Arg.Any<DateOnly?>());
        await _fredClient.DidNotReceive().GetReleaseDates(99, Arg.Any<DateOnly?>());

        var releases = _releaseRepo.GetAll().ToList();
        releases.Should().HaveCount(1, "both series share FRED release 10");
        releases[0].ReleaseId.Should().Be(10);
        releases[0].Name.Should().Be("Consumer Price Index");
        releases[0].PressRelease.Should().BeTrue();
        releases[0]
            .Importance.Should()
            .Be(FredReleaseImportance.High, "CPI is a curated tier-1 release");

        var series = _seriesRepo.GetAll().ToList();
        series.Should().OnlyContain(s => s.FredReleaseId == releases[0].Id);

        var dates = _dateRepo.GetAll().ToList();
        dates.Should().HaveCount(2, "only tracked releases' parseable dates are stored");
        dates
            .Select(d => d.Date)
            .Should()
            .BeEquivalentTo([new DateOnly(2026, 6, 11), new DateOnly(2026, 7, 14)]);
        dates.Should().OnlyContain(d => d.FredReleaseId == releases[0].Id);
    }

    // Only US FRED series are linked to the calendar: FRED is never asked about another
    // publisher's id, which it would refuse and so end the cycle before any date imports.
    [Fact]
    public async Task Import_SeriesOutsideTheUsFredCalendar_AreNeverLinked()
    {
        _seriesRepo.Add(new FredSeries { SeriesId = "CPIAUCSL", Title = "CPI All Items" });
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "BOC-V39079",
                Title = "Bank of Canada Target for the Overnight Rate",
                CountryCode = "CA",
                Source = IndicatorSource.BankOfCanada,
                SourceKey = "V39079",
            }
        );
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "QCAR628BIS",
                Title = "Real Residential Property Prices for Canada",
                CountryCode = "CA",
            }
        );
        await _seriesRepo.SaveChanges();
        var cpiRelease = new FredReleaseRecord
        {
            Id = 10,
            Name = "Consumer Price Index",
            PressRelease = true,
        };
        _fredClient.GetSeriesRelease("CPIAUCSL").Returns(Task.FromResult(cpiRelease));
        SetupReleaseDates(
            new FredReleaseDateRecord
            {
                ReleaseId = 10,
                ReleaseName = "Consumer Price Index",
                Date = "2026-11-13",
            }
        );

        await _sut.Import(CancellationToken.None);

        await _fredClient.Received(1).GetSeriesRelease("CPIAUCSL");
        await _fredClient.DidNotReceive().GetSeriesRelease("BOC-V39079");
        await _fredClient.DidNotReceive().GetSeriesRelease("QCAR628BIS");
        _dateRepo.GetAll().Select(d => d.Date).Should().Equal(new DateOnly(2026, 11, 13));
    }

    [Fact]
    public async Task Import_ContinuousCarryForwardRelease_DropsItButKeepsGenuinePeriodicRelease()
    {
        // The FOMC Press Release is driven by the DFEDTARL/DFEDTARU target range,
        // a daily 7-day rate level whose value is carried forward every calendar
        // day. With include_release_dates_with_no_data=true, FRED fills a release
        // date for EVERY day — including weekends — producing a phantom daily
        // "FOMC Press Release". A genuine periodic release (CPI) prints on real
        // distinct scheduled dates and never on a weekend.
        _seriesRepo.Add(new FredSeries { SeriesId = "DFEDTARU", Title = "Fed Funds Upper" });
        _seriesRepo.Add(new FredSeries { SeriesId = "CPIAUCSL", Title = "CPI All Items" });
        await _seriesRepo.SaveChanges();

        var fomcRelease = new FredReleaseRecord
        {
            Id = 101,
            Name = "FOMC Press Release",
            PressRelease = true,
        };
        var cpiRelease = new FredReleaseRecord
        {
            Id = 10,
            Name = "Consumer Price Index",
            PressRelease = true,
        };
        _fredClient.GetSeriesRelease("DFEDTARU").Returns(Task.FromResult(fomcRelease));
        _fredClient.GetSeriesRelease("CPIAUCSL").Returns(Task.FromResult(cpiRelease));
        SetupReleaseDates(
            // FOMC carried forward every day, incl. a Sat (20th) and Sun (21st).
            new FredReleaseDateRecord { ReleaseId = 101, Date = "2026-06-19" }, // Fri
            new FredReleaseDateRecord { ReleaseId = 101, Date = "2026-06-20" }, // Sat
            new FredReleaseDateRecord { ReleaseId = 101, Date = "2026-06-21" }, // Sun
            new FredReleaseDateRecord { ReleaseId = 101, Date = "2026-06-22" }, // Mon
            // Genuine CPI print on one real weekday date.
            new FredReleaseDateRecord { ReleaseId = 10, Date = "2026-06-11" }
        );

        await _sut.Import(CancellationToken.None);

        var fomc = _releaseRepo.GetAll().Single(r => r.ReleaseId == 101);
        var cpi = _releaseRepo.GetAll().Single(r => r.ReleaseId == 10);

        var dates = _dateRepo.GetAll().ToList();
        dates
            .Should()
            .OnlyContain(
                d => d.FredReleaseId == cpi.Id,
                "the carried-forward FOMC press release must not appear on the calendar at all"
            );
        dates
            .Select(d => d.Date)
            .Should()
            .BeEquivalentTo(
                [new DateOnly(2026, 6, 11)],
                "only the genuine periodic CPI date survives"
            );
        dates
            .Should()
            .NotContain(d => d.FredReleaseId == fomc.Id, "no FOMC phantom on weekdays either");
    }

    [Fact]
    public async Task Import_DateAlreadyStored_InsertsOnlyTheNewDate()
    {
        var release = new FredRelease { ReleaseId = 10, Name = "Consumer Price Index" };
        _releaseRepo.Add(release);
        await _releaseRepo.SaveChanges();
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "CPIAUCSL",
                Title = "CPI All Items",
                FredReleaseId = release.Id,
            }
        );
        await _seriesRepo.SaveChanges();
        _dateRepo.Add(new FredReleaseDate { FredReleaseId = release.Id, Date = new(2026, 6, 11) });
        await _dateRepo.SaveChanges();

        SetupReleaseDates(
            new FredReleaseDateRecord
            {
                ReleaseId = 10,
                ReleaseName = "Consumer Price Index",
                Date = "2026-06-11",
            },
            new FredReleaseDateRecord
            {
                ReleaseId = 10,
                ReleaseName = "Consumer Price Index",
                Date = "2026-07-14",
            }
        );

        await _sut.Import(CancellationToken.None);

        // Every series is already linked, so no series/release lookups happen.
        await _fredClient.DidNotReceive().GetSeriesRelease(Arg.Any<string>());

        var dates = _dateRepo.GetAll().ToList();
        dates.Should().HaveCount(2, "the already-stored date must not be duplicated");
        dates
            .Select(d => d.Date)
            .Should()
            .BeEquivalentTo([new DateOnly(2026, 6, 11), new DateOnly(2026, 7, 14)]);
    }

    // A government shutdown moves a print: FRED drops the old date and lists the new one.
    [Fact]
    public async Task Import_UpcomingDateFredNoLongerLists_IsRemovedAndPastDatesStay()
    {
        // The import drops every date of a release FRED lists on a weekend (a carry-forward fill), so
        // the listed dates are weekdays whatever day the suite runs; it failed on Sundays and Mondays.
        static DateOnly Weekday(DateOnly date) =>
            date.DayOfWeek switch
            {
                DayOfWeek.Saturday => date.AddDays(2),
                DayOfWeek.Sunday => date.AddDays(1),
                _ => date,
            };
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var past = today.AddDays(-40);
        var dropped = Weekday(today.AddDays(20));
        var moved = Weekday(today.AddDays(48));
        var release = new FredRelease { ReleaseId = 50, Name = "Employment Situation" };
        _releaseRepo.Add(release);
        await _releaseRepo.SaveChanges();
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "PAYEMS",
                Title = "All Employees, Total Nonfarm",
                FredReleaseId = release.Id,
            }
        );
        await _seriesRepo.SaveChanges();
        _dateRepo.Add(new FredReleaseDate { FredReleaseId = release.Id, Date = past });
        _dateRepo.Add(new FredReleaseDate { FredReleaseId = release.Id, Date = dropped });
        await _dateRepo.SaveChanges();
        SetupReleaseDates(
            new FredReleaseDateRecord
            {
                ReleaseId = 50,
                ReleaseName = "Employment Situation",
                Date = moved.ToString("yyyy-MM-dd"),
            }
        );

        await _sut.Import(CancellationToken.None);

        _dateRepo.GetAll().Select(d => d.Date).OrderBy(d => d).ToList().Should().Equal(past, moved);
    }

    [Fact]
    public async Task Import_ReleaseStoredWithStaleImportance_IsRestampedFromTheCuratedMap()
    {
        // Releases created before the curated importance map existed (or before their
        // entry changed) carry a stale tier; the importer re-stamps every cycle so the
        // map is the single source of truth.
        var cpi = new FredRelease
        {
            ReleaseId = 10,
            Name = "Consumer Price Index",
            Importance = FredReleaseImportance.Low,
        };
        _releaseRepo.Add(cpi);
        await _releaseRepo.SaveChanges();
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "CPIAUCSL",
                Title = "CPI All Items",
                FredReleaseId = cpi.Id,
            }
        );
        await _seriesRepo.SaveChanges();

        SetupReleaseDates();

        await _sut.Import(CancellationToken.None);

        _releaseRepo
            .GetAll()
            .Single(r => r.ReleaseId == 10)
            .Importance.Should()
            .Be(FredReleaseImportance.High);
    }

    [Fact]
    public async Task Import_OneReleaseFetchFails_OtherReleasesStillImport()
    {
        // The production freeze root cause: one failed fetch aborted the whole
        // cycle, so NOTHING imported for weeks. A failing release must only skip
        // itself — every other tracked release still lands its dates.
        var ppi = new FredRelease { ReleaseId = 46, Name = "Producer Price Index" };
        var cpi = new FredRelease { ReleaseId = 10, Name = "Consumer Price Index" };
        _releaseRepo.Add(ppi);
        _releaseRepo.Add(cpi);
        await _releaseRepo.SaveChanges();
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "PPIFIS",
                Title = "PPI Final Demand",
                FredReleaseId = ppi.Id,
            }
        );
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "CPIAUCSL",
                Title = "CPI All Items",
                FredReleaseId = cpi.Id,
            }
        );
        await _seriesRepo.SaveChanges();

        _fredClient
            .GetReleaseDates(46, Arg.Any<DateOnly?>())
            .Returns<Task<List<FredReleaseDateRecord>>>(_ =>
                throw new HttpRequestException("FRED 504")
            );
        _fredClient
            .GetReleaseDates(10, Arg.Any<DateOnly?>())
            .Returns(
                Task.FromResult(
                    new List<FredReleaseDateRecord>
                    {
                        new() { ReleaseId = 10, Date = "2026-07-14" },
                    }
                )
            );

        await _sut.Import(CancellationToken.None);

        var dates = _dateRepo.GetAll().ToList();
        dates.Should().ContainSingle("the CPI date must land even though the PPI fetch failed");
        dates[0].FredReleaseId.Should().Be(cpi.Id);
        dates[0].Date.Should().Be(new DateOnly(2026, 7, 14));
    }

    [Fact]
    public async Task Import_FredOutagePage_AbortsCycleInsteadOfSkippingTheRelease()
    {
        // Unlike one release's 504, an outage page answers every release the same way, so the
        // per-release skip must not swallow it.
        var cpi = new FredRelease { ReleaseId = 10, Name = "Consumer Price Index" };
        var ppi = new FredRelease { ReleaseId = 46, Name = "Producer Price Index" };
        _releaseRepo.Add(cpi);
        _releaseRepo.Add(ppi);
        await _releaseRepo.SaveChanges();
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "CPIAUCSL",
                Title = "CPI All Items",
                FredReleaseId = cpi.Id,
            }
        );
        _seriesRepo.Add(
            new FredSeries
            {
                SeriesId = "PPIFIS",
                Title = "PPI Final Demand",
                FredReleaseId = ppi.Id,
            }
        );
        await _seriesRepo.SaveChanges();
        _fredClient
            .GetReleaseDates(10, Arg.Any<DateOnly?>())
            .Returns<Task<List<FredReleaseDateRecord>>>(_ =>
                throw new FredUnavailableException("outage page", HttpStatusCode.OK)
            );

        var act = () => _sut.Import(CancellationToken.None);

        await act.Should().ThrowAsync<FredUnavailableException>();
        await _fredClient.DidNotReceive().GetReleaseDates(46, Arg.Any<DateOnly?>());
    }

    [Fact]
    public async Task Import_EveryTrackedReleaseCarriedForward_PersistsNoDatesAndDoesNotThrow()
    {
        // When every tracked release is a weekend-flagged carry-forward, the drop
        // empties the parsed list. The importer must return cleanly with no calendar
        // rows — and crucially without throwing: the date-range computation right
        // after the drop calls Min/Max, which throw on an empty sequence.
        _seriesRepo.Add(new FredSeries { SeriesId = "DFEDTARU", Title = "Fed Funds Upper" });
        await _seriesRepo.SaveChanges();

        var fomcRelease = new FredReleaseRecord
        {
            Id = 101,
            Name = "FOMC Press Release",
            PressRelease = true,
        };
        _fredClient.GetSeriesRelease("DFEDTARU").Returns(Task.FromResult(fomcRelease));
        SetupReleaseDates(
            new FredReleaseDateRecord { ReleaseId = 101, Date = "2026-06-19" }, // Fri
            new FredReleaseDateRecord { ReleaseId = 101, Date = "2026-06-20" }, // Sat
            new FredReleaseDateRecord { ReleaseId = 101, Date = "2026-06-21" }, // Sun
            new FredReleaseDateRecord { ReleaseId = 101, Date = "2026-06-22" } // Mon
        );

        var import = async () => await _sut.Import(CancellationToken.None);

        await import.Should().NotThrowAsync();
        _dateRepo
            .GetAll()
            .ToList()
            .Should()
            .BeEmpty("a release seen on any weekend is a carry-forward and contributes no dates");
    }

    // The calendar's window starts on 2026-12-01 under this clock, so history ends the day before.
    private static readonly DateOnly HistoryFloor = new(2020, 1, 1);
    private static readonly DateOnly HistoryEnd = new(2026, 11, 30);
    private static readonly TimeProvider December2026 = new FixedClock(
        new DateTimeOffset(2026, 12, 22, 21, 0, 0, TimeSpan.Zero)
    );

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

    private static Task<List<FredReleaseDateRecord>> Listed(int releaseId, string[] dates) =>
        Task.FromResult(
            dates
                .Select(date => new FredReleaseDateRecord { ReleaseId = releaseId, Date = date })
                .ToList()
        );

    private void SetupHistory(int releaseId, params string[] dates) =>
        _fredClient
            .GetReleaseDates(releaseId, HistoryFloor, HistoryEnd, false)
            .Returns(_ => Listed(releaseId, dates));

    private Task ReceivedHistoryCalls(int count, int releaseId) =>
        _fredClient
            .Received(count)
            .GetReleaseDates(releaseId, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), false);

    private List<string> Stored(FredRelease release) =>
        _dateRepo
            .GetAll()
            .Where(date => date.FredReleaseId == release.Id)
            .Select(date => date.Date)
            .Order()
            .AsEnumerable()
            .Select(date => date.ToString("yyyy-MM-dd"))
            .ToList();

    // Tiers are stored Low here, as on a release tracked before the map had it: the backfill must
    // read them after the import re-stamps them.
    [Fact]
    public async Task Import_HighAndMediumReleasesWithoutHistory_AreFilledBackTo2020()
    {
        var cpi = await Track(10, "Consumer Price Index", "2026-06-11");
        var claims = await Track(180, "Unemployment Insurance Weekly Claims Report", "2026-06-04");
        SetupHistory(10, "2019-12-11", "2020-01-14", "not-a-date", "2020-02-13", "2026-12-10");
        SetupHistory(180, "2020-01-02", "2020-01-09");

        await Sut(December2026).Import(CancellationToken.None);

        Stored(cpi).Should().Equal("2020-01-14", "2020-02-13", "2026-06-11");
        Stored(claims).Should().Equal("2020-01-02", "2020-01-09", "2026-06-04");
        await ReceivedHistoryCalls(1, 10);
        await ReceivedHistoryCalls(1, 180);
    }

    [Fact]
    public async Task Import_LowAndCarriedForwardReleases_AreNotFilledBack()
    {
        await Track(18, "H.15 Selected Interest Rates");
        await Track(101, "FOMC Press Release");
        await Track(20, "H.4.1 Factors Affecting Reserve Balances");
        // FRED fills a whole weekend of release 20 in this cycle's window.
        _fredClient
            .GetReleaseDates(20, new DateOnly(2026, 12, 1))
            .Returns(_ => Listed(20, ["2026-12-18", "2026-12-19", "2026-12-20"]));

        await Sut(December2026).Import(CancellationToken.None);

        await ReceivedHistoryCalls(0, 18);
        await ReceivedHistoryCalls(0, 101);
        await ReceivedHistoryCalls(0, 20);
    }

    // The rolling window reads a whole weekend as a daily fill and drops the release's dates.
    [Fact]
    public async Task Import_HistoryHoldsAWholeWeekend_KeepsEveryDateAndDeletesNone()
    {
        var jobs = await Track(50, "Employment Situation", "2024-07-05", "2026-06-05");
        SetupHistory(50, "2020-01-10", "2020-02-08", "2020-02-09", "2020-03-06");

        await Sut(December2026).Import(CancellationToken.None);

        Stored(jobs)
            .Should()
            .Equal(
                "2020-01-10",
                "2020-02-08",
                "2020-02-09",
                "2020-03-06",
                "2024-07-05",
                "2026-06-05"
            );
    }

    [Fact]
    public async Task Import_HistoryFetchFailsForOneRelease_TheOthersAreFilledAndItIsRetried()
    {
        var cpi = await Track(10, "Consumer Price Index");
        var ppi = await Track(46, "Producer Price Index");
        var fails = true;
        _fredClient
            .GetReleaseDates(10, HistoryFloor, HistoryEnd, false)
            .Returns(_ =>
                fails ? throw new HttpRequestException("FRED 504") : Listed(10, ["2020-01-14"])
            );
        SetupHistory(46, "2020-01-15");
        var sut = Sut(December2026);

        await sut.Import(CancellationToken.None);

        Stored(cpi).Should().BeEmpty();
        Stored(ppi).Should().Equal("2020-01-15");

        fails = false;
        await sut.Import(CancellationToken.None);

        Stored(cpi).Should().Equal("2020-01-14");
        await ReceivedHistoryCalls(2, 10);
        await ReceivedHistoryCalls(1, 46);
    }

    [Fact]
    public async Task Import_OutagePageDuringTheHistory_AbortsTheCycle()
    {
        await Track(10, "Consumer Price Index");
        await Track(46, "Producer Price Index");
        _fredClient
            .GetReleaseDates(10, HistoryFloor, HistoryEnd, false)
            .Returns<Task<List<FredReleaseDateRecord>>>(_ =>
                throw new FredUnavailableException("outage page", HttpStatusCode.OK)
            );

        var act = () => Sut(December2026).Import(CancellationToken.None);

        await act.Should().ThrowAsync<FredUnavailableException>();
        await ReceivedHistoryCalls(0, 46);
    }

    // A first date up to three months after the floor counts as covered; a later one does not.
    [Theory]
    [InlineData("2020-01-14", 0)]
    [InlineData("2020-04-01", 0)]
    [InlineData("2020-04-02", 1)]
    public async Task Import_EarliestStoredDate_DecidesWhetherHistoryIsAskedFor(
        string earliest,
        int calls
    )
    {
        await Track(10, "Consumer Price Index", earliest, "2026-06-11");

        await Sut(December2026).Import(CancellationToken.None);

        await ReceivedHistoryCalls(calls, 10);
    }

    [Fact]
    public async Task Import_PartOfTheHistoryIsStored_AddsOnlyTheMissingDates()
    {
        var cpi = await Track(10, "Consumer Price Index", "2025-01-15", "2026-06-11");
        var before = _dateRepo.GetAll().Select(date => date.Id).ToList();
        SetupHistory(10, "2020-01-14", "2020-01-14", "2025-01-15", "2025-02-12", "2026-06-11");

        await Sut(December2026).Import(CancellationToken.None);

        Stored(cpi).Should().Equal("2020-01-14", "2025-01-15", "2025-02-12", "2026-06-11");
        _dateRepo.GetAll().Select(date => date.Id).ToList().Should().Contain(before);
    }

    [Theory]
    [InlineData("2024-01-01", "2024-01-01")]
    [InlineData("2010-01-01", "2020-01-01")]
    public async Task Import_ConfiguredHistoryStart_OnlyMovesTheFloorLater(
        string configured,
        string floor
    )
    {
        await Track(10, "Consumer Price Index", "2026-06-11");

        await Sut(December2026, DateTime.Parse(configured)).Import(CancellationToken.None);

        await _fredClient.Received(1).GetReleaseDates(10, DateOnly.Parse(floor), HistoryEnd, false);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
