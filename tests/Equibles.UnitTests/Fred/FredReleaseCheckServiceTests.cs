using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Configuration;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.Repositories;
using Equibles.Integrations.Fred.Contracts;
using Equibles.Integrations.Fred.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.UnitTests.Fred;

public class FredReleaseCheckServiceTests
{
    private static readonly InMemoryDatabaseRoot Root = new();

    // A Friday in standard time: the window opens at 13:25 UTC.
    private static readonly DateOnly ReleaseDay = new(2026, 12, 4);
    private static readonly DateTime LastImport = new(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc);

    private readonly EquiblesFinancialDbContext _context;
    private readonly IFredClient _fredClient = Substitute.For<IFredClient>();
    private readonly FredImportService _importService;
    private readonly FredReleaseCheckService _sut;

    public FredReleaseCheckServiceTests()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), Root)
            .Options;
        _context = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new FredModuleConfiguration() }
        );
        Seed();

        var services = new ServiceCollection();
        services.AddSingleton(_context);
        services.AddScoped<FredSeriesRepository>();
        services.AddScoped<FredReleaseDateRepository>();
        var scopeFactory = services
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

        _fredClient
            .GetSeriesModification(default, default)
            .ReturnsForAnyArgs(FredSeriesModification.NotModified);
        _importService = Substitute.For<FredImportService>(
            scopeFactory,
            NullLogger<FredImportService>.Instance,
            _fredClient,
            Options.Create(new WorkerOptions()),
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new FredScraperOptions())
        );
        _sut = new FredReleaseCheckService(
            scopeFactory,
            NullLogger<FredReleaseCheckService>.Instance,
            _fredClient,
            _importService
        );
    }

    private void Seed()
    {
        Release(50, FredReleaseImportance.High, [ReleaseDay], "PAYEMS", "UNRATE");
        Release(180, FredReleaseImportance.Medium, [ReleaseDay], "ICSA");
        Release(18, FredReleaseImportance.Low, [ReleaseDay, ReleaseDay.AddDays(2)], "DGS10");
        Release(10, FredReleaseImportance.High, [ReleaseDay.AddDays(1)], "CPIAUCSL");
        _context.SaveChanges();
    }

    private void Release(
        int releaseId,
        FredReleaseImportance importance,
        DateOnly[] dates,
        params string[] seriesIds
    )
    {
        var release = new FredRelease
        {
            ReleaseId = releaseId,
            Name = $"Release {releaseId}",
            Importance = importance,
        };
        foreach (var date in dates)
        {
            release.ReleaseDates.Add(new FredReleaseDate { Date = date });
        }
        foreach (var seriesId in seriesIds)
        {
            release.Series.Add(
                new FredSeries
                {
                    SeriesId = seriesId,
                    Title = seriesId,
                    LastUpdated = LastImport,
                }
            );
        }
        _context.Add(release);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Check_IceSpreads_ImportsWithOrWithoutACalendarDate(bool scheduled)
    {
        var day = new DateOnly(2026, 12, 16);
        string[] spreads =
        [
            "BAMLC0A0CM",
            "BAMLC0A4CBBB",
            "BAMLH0A1HYBB",
            "BAMLH0A2HYB",
            "BAMLH0A3HYC",
        ];
        Release(999, FredReleaseImportance.Low, scheduled ? [day] : [], spreads);
        var tracked = _context.Set<FredSeries>().Local;
        foreach (var spread in tracked.Where(s => spreads.Contains(s.SeriesId)))
        {
            spread.LastUpdated = Utc(12, 16, 13, 0).UtcDateTime;
            spread.ObservationEnd = day.AddDays(-2);
            spread.Frequency = "D";
            _fredClient
                .GetSeriesModification(spread.SeriesId, Arg.Any<DateTimeOffset?>())
                .Returns(new FredSeriesModification(true, Utc(12, 16, 15, 28)));
        }
        await _context.SaveChangesAsync();

        var days = await _sut.ReleaseDays(day, day, CancellationToken.None);
        days.Should().ContainSingle().Which.Should().Be(day);

        var waiting = await _sut.Check(day, new HashSet<string>(), CancellationToken.None);

        waiting.Should().BeTrue();
        await _importService
            .Received(5)
            .ImportRecent(
                Arg.Is<FredSeries>(s => spreads.Contains(s.SeriesId)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Check_ChicagoFedWeeklyRelease_ImportsAllFourAndSkipsThemOnTheNextPass()
    {
        var day = new DateOnly(2026, 12, 16);
        string[] indexes = ["NFCI", "NFCIRISK", "NFCICREDIT", "NFCILEVERAGE"];
        Release(999, FredReleaseImportance.Low, [], indexes);
        var tracked = _context.Set<FredSeries>().Local;
        foreach (var series in tracked.Where(s => indexes.Contains(s.SeriesId)))
        {
            series.Frequency = "W";
            _fredClient
                .GetSeriesModification(series.SeriesId, Arg.Any<DateTimeOffset?>())
                .Returns(new FredSeriesModification(true, Utc(12, 16, 14, 0)));
        }
        await _context.SaveChangesAsync();

        var refreshed = new HashSet<string>();
        (await _sut.Check(day, refreshed, CancellationToken.None)).Should().BeFalse();
        (await _sut.Check(day, refreshed, CancellationToken.None)).Should().BeFalse();

        refreshed.Should().BeEquivalentTo(indexes);
        foreach (var index in indexes)
            await _fredClient.Received(1).GetSeriesModification(index, Arg.Any<DateTimeOffset?>());
    }

    [Fact]
    public async Task Check_AsksOnlySeriesOfHighAndMediumReleasesScheduledThatDay()
    {
        var waiting = await _sut.Check(ReleaseDay, new HashSet<string>(), CancellationToken.None);

        waiting.Should().BeTrue();
        var asked = _fredClient
            .ReceivedCalls()
            .Select(call => (string)call.GetArguments()[0])
            .ToList();
        asked.Should().BeEquivalentTo("PAYEMS", "UNRATE", "ICSA");
        await _fredClient
            .Received()
            .GetSeriesModification("PAYEMS", new DateTimeOffset(LastImport));
        await _importService.DidNotReceiveWithAnyArgs().ImportRecent(default, default);
    }

    [Fact]
    public async Task Check_SeriesAlreadyRefreshedThatDay_AreNotAskedAgain()
    {
        var refreshed = new HashSet<string> { "PAYEMS", "UNRATE", "ICSA" };

        var waiting = await _sut.Check(ReleaseDay, refreshed, CancellationToken.None);

        waiting.Should().BeFalse();
        _fredClient.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Check_ChangedAfterTheWindowOpened_ImportsTheSeriesAndStopsCheckingIt()
    {
        _fredClient
            .GetSeriesModification("PAYEMS", Arg.Any<DateTimeOffset?>())
            .Returns(new FredSeriesModification(true, Utc(12, 4, 13, 50)));
        var refreshed = new HashSet<string>();

        var waiting = await _sut.Check(ReleaseDay, refreshed, CancellationToken.None);

        await _importService
            .Received(1)
            .ImportRecent(
                Arg.Is<FredSeries>(s => s.SeriesId == "PAYEMS"),
                Arg.Any<CancellationToken>()
            );
        refreshed.Should().BeEquivalentTo("PAYEMS");
        waiting.Should().BeTrue("UNRATE and ICSA still wait");
    }

    [Fact]
    public async Task Check_ChangedSinceTheLastImportButBeforeTheWindow_ImportsAndKeepsChecking()
    {
        _fredClient
            .GetSeriesModification("PAYEMS", Arg.Any<DateTimeOffset?>())
            .Returns(new FredSeriesModification(true, Utc(12, 3, 21, 0)));
        var refreshed = new HashSet<string>();

        await _sut.Check(ReleaseDay, refreshed, CancellationToken.None);

        await _importService
            .Received(1)
            .ImportRecent(
                Arg.Is<FredSeries>(s => s.SeriesId == "PAYEMS"),
                Arg.Any<CancellationToken>()
            );
        refreshed.Should().BeEmpty();
    }

    [Fact]
    public async Task Check_FullAnswerNoNewerThanTheLastImport_ImportsNothing()
    {
        _fredClient
            .GetSeriesModification("PAYEMS", Arg.Any<DateTimeOffset?>())
            .Returns(new FredSeriesModification(true, Utc(12, 3, 14, 0)));
        var refreshed = new HashSet<string>();

        await _sut.Check(ReleaseDay, refreshed, CancellationToken.None);

        await _importService.DidNotReceiveWithAnyArgs().ImportRecent(default, default);
        refreshed.Should().BeEmpty();
    }

    [Fact]
    public async Task Check_OneSeriesFailsWithANonHttpError_TheOthersAreStillAsked()
    {
        // Every series fails, so whichever comes first, the old pass would have stopped after one.
        _fredClient
            .GetSeriesModification(default, default)
            .ReturnsForAnyArgs<Task<FredSeriesModification>>(_ =>
                throw new InvalidOperationException("database fault")
            );
        var refreshed = new HashSet<string>();

        var waiting = await _sut.Check(ReleaseDay, refreshed, CancellationToken.None);

        var asked = _fredClient
            .ReceivedCalls()
            .Select(call => (string)call.GetArguments()[0])
            .ToList();
        asked.Should().BeEquivalentTo("PAYEMS", "UNRATE", "ICSA");
        waiting.Should().BeTrue();
        refreshed.Should().BeEmpty();
    }

    [Fact]
    public async Task Check_DailySeriesChangedInTheWindow_ImportsButKeepsChecking()
    {
        var release = new FredRelease
        {
            ReleaseId = 101,
            Name = "Release 101",
            Importance = FredReleaseImportance.High,
        };
        release.ReleaseDates.Add(new FredReleaseDate { Date = ReleaseDay });
        release.Series.Add(
            new FredSeries
            {
                SeriesId = "DFEDTARU",
                Title = "DFEDTARU",
                Frequency = "D",
                LastUpdated = LastImport,
            }
        );
        _context.Add(release);
        await _context.SaveChangesAsync();
        _fredClient
            .GetSeriesModification("DFEDTARU", Arg.Any<DateTimeOffset?>())
            .Returns(new FredSeriesModification(true, Utc(12, 4, 14, 5)));
        var refreshed = new HashSet<string>();

        var waiting = await _sut.Check(ReleaseDay, refreshed, CancellationToken.None);

        await _importService
            .Received(1)
            .ImportRecent(
                Arg.Is<FredSeries>(s => s.SeriesId == "DFEDTARU"),
                Arg.Any<CancellationToken>()
            );
        refreshed.Should().NotContain("DFEDTARU", "its morning value need not be the 14:00 print");
        waiting.Should().BeTrue();
    }

    [Fact]
    public async Task ReleaseDays_ListsDaysWithAHighOrMediumRelease()
    {
        var days = await _sut.ReleaseDays(
            ReleaseDay.AddDays(-1),
            ReleaseDay.AddDays(3),
            CancellationToken.None
        );

        days.Should().BeEquivalentTo([ReleaseDay, ReleaseDay.AddDays(1)]);
    }

    private static DateTimeOffset Utc(int month, int day, int hour, int minute) =>
        new(2026, month, day, hour, minute, 0, TimeSpan.Zero);
}
