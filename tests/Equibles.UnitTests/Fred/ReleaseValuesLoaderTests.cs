using System.Globalization;
using Equibles.Data;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.Repositories;
using Equibles.Fred.Repositories.Releases;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.UnitTests.Fred;

/// <summary>
/// No vintages are kept, so a calendar row states a value only while it is still that row's, and never an older period's
/// value as what a release published.
/// </summary>
public sealed class ReleaseValuesLoaderTests : IDisposable
{
    private static readonly InMemoryDatabaseRoot Root = new();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private static readonly DateOnly LastRelease = Today.AddDays(-5);
    private static readonly DateOnly OlderRelease = Today.AddDays(-35);
    private static readonly DateOnly NextRelease = Today.AddDays(25);
    private static readonly DateOnly Newest = Today.AddDays(-40);
    private static readonly DateOnly Before = Today.AddDays(-70);

    private readonly EquiblesFinancialDbContext _context = new(
        new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), Root)
            .Options,
        new IModuleConfiguration[] { new FredModuleConfiguration() }
    );

    public void Dispose() => _context.Dispose();

    [Fact]
    public async Task UpcomingRow_StatesTheNewestValueAsPrevious()
    {
        var release = Release();
        Observe(Series(release, "CPIAUCSL"), (Before, 1m, Before), (Newest, 2m, LastRelease));

        var row = (await Load(release, NextRelease))[NextRelease];

        row.Status.Should().Be(ReleaseValueStatus.Upcoming);
        var reading = row.Readings.Should().ContainSingle().Subject;
        reading.Actual.Should().BeNull();
        reading.Previous.Should().Be(2m);
        reading.PreviousDate.Should().Be(Newest);
        reading.Change.Should().BeNull();
    }

    [Fact]
    public async Task LatestRow_WithAPrintStoredSinceTheRelease_StatesActualPreviousAndChange()
    {
        var release = Release();
        Observe(Series(release, "CPIAUCSL"), (Before, 1m, Before), (Newest, 2.5m, LastRelease));

        var row = (await Load(release, LastRelease))[LastRelease];

        row.Status.Should().Be(ReleaseValueStatus.Released);
        var reading = row.Readings.Should().ContainSingle().Subject;
        reading.Actual.Should().Be(2.5m);
        reading.ActualDate.Should().Be(Newest);
        reading.Previous.Should().Be(1m);
        reading.PreviousDate.Should().Be(Before);
        reading.Change.Should().Be(1.5m);
    }

    // The value on file was stored a day before the release, so it belongs to an earlier one.
    [Fact]
    public async Task LatestRow_WhosePrintHasNotArrived_IsPending()
    {
        var release = Release();
        Observe(
            Series(release, "CPIAUCSL"),
            (Before, 1m, Before),
            (Newest, 2m, LastRelease.AddDays(-1))
        );

        var row = (await Load(release, LastRelease))[LastRelease];

        row.Status.Should().Be(ReleaseValueStatus.Pending);
        var reading = row.Readings.Should().ContainSingle().Subject;
        reading.Actual.Should().BeNull();
        reading.Previous.Should().Be(2m);
        reading.PreviousDate.Should().Be(Newest);
    }

    [Fact]
    public async Task OlderPastRow_StatesNoValue()
    {
        var release = Release();
        Observe(Series(release, "CPIAUCSL"), (Before, 1m, OlderRelease), (Newest, 2m, LastRelease));

        var rows = await Load(release, OlderRelease, LastRelease);

        rows[OlderRelease].Status.Should().Be(ReleaseValueStatus.Past);
        rows[OlderRelease].Readings.Should().BeEmpty();
        rows[LastRelease].Status.Should().Be(ReleaseValueStatus.Released);
    }

    [Fact]
    public async Task SeriesOfOneRelease_AreJudgedSeparately_AndOnlyTheHeadlineIsMarked()
    {
        var release = Release();
        Observe(Series(release, "CPIAUCSL"), (Before, 1m, Before), (Newest, 2m, LastRelease));
        Observe(Series(release, "CPILFESL"), (Before, 3m, Before), (Newest, 4m, OlderRelease));
        Series(release, "CPIENGSL");

        var row = (await Load(release, LastRelease))[LastRelease];

        row.Status.Should().Be(ReleaseValueStatus.Released);
        row.Headline.SeriesId.Should().Be("CPIAUCSL");
        row.Headline.Actual.Should().Be(2m);
        var core = row.Readings.Single(r => r.SeriesId == "CPILFESL");
        core.IsHeadline.Should().BeFalse();
        core.Actual.Should().BeNull();
        core.Previous.Should().Be(4m);
        row.Readings.Single(r => r.SeriesId == "CPIENGSL").Previous.Should().BeNull();
    }

    [Fact]
    public async Task SeveralSeriesWithoutACuratedHeadline_MarkNone()
    {
        var release = Release();
        Series(release, "ONE");
        Series(release, "TWO");

        var row = (await Load(release, NextRelease))[NextRelease];

        row.Headline.Should().BeNull();
        row.Readings.Should().HaveCount(2);
    }

    // GDPPOT carries estimates years ahead, and a series its publisher ended would stay pending for good.
    [Fact]
    public async Task ProjectedPeriodsAndEndedSeries_AreNeverStated()
    {
        var release = Release();
        Observe(
            Series(release, "GDPPOT"),
            (Before, 1m, Before),
            (Newest, 2m, LastRelease),
            (Today.AddYears(5), 9m, LastRelease)
        );
        Series(release, "ENDED").Discontinued = true;

        var row = (await Load(release, LastRelease))[LastRelease];

        var reading = row.Readings.Should().ContainSingle().Subject;
        reading.IsHeadline.Should().BeTrue();
        reading.Actual.Should().Be(2m);
    }

    // A first import on the morning of a release stores every period that day, the newest still being the older one; the
    // schedule's stated period tells it from an import that came after the print.
    [Theory]
    [InlineData(1, ReleaseValueStatus.Pending)]
    [InlineData(0, ReleaseValueStatus.Released)]
    public async Task FirstImport_OnAReleaseThatStatesItsPeriod_IsReadByThatPeriod(
        int monthsAhead,
        ReleaseValueStatus expected
    )
    {
        var month = new DateOnly(Newest.Year, Newest.Month, 1);
        var release = Release(
            month.AddMonths(monthsAhead).ToString("MMMM yyyy", CultureInfo.InvariantCulture)
        );
        Observe(
            Series(release, "STATCAN-V1446859483"),
            (month.AddMonths(-1), 1m, LastRelease),
            (month, 2m, LastRelease)
        );

        var row = (await Load(release, LastRelease))[LastRelease];

        row.Status.Should().Be(expected);
        var reading = row.Readings.Should().ContainSingle().Subject;
        reading.Actual.Should().Be(expected == ReleaseValueStatus.Released ? 2m : (decimal?)null);
        reading.Previous.Should().Be(expected == ReleaseValueStatus.Released ? 1m : 2m);
    }

    [Theory]
    [InlineData("Third quarter 2026", "2026-07-01", ReleaseValueStatus.Released)]
    [InlineData("fourth quarter 2026", "2026-07-01", ReleaseValueStatus.Pending)]
    [InlineData("2025 (revised data)", "2025-01-01", ReleaseValueStatus.Pending)]
    public async Task AStatedPeriod_IsReadAsTheScheduleWordsIt_AndAnyOtherWordingStaysPending(
        string stated,
        string period,
        ReleaseValueStatus expected
    )
    {
        var release = Release(stated);
        var newest = DateOnly.Parse(period, CultureInfo.InvariantCulture);
        Observe(
            Series(release, "STATCAN-V61915304", "Q"),
            (newest.AddMonths(-3), 1m, OlderRelease),
            (newest, 2m, LastRelease)
        );

        (await Load(release, LastRelease))[LastRelease].Status.Should().Be(expected);
    }

    [Fact]
    public async Task SameQuarter_AdvanceObservationDoesNotConfirmARevision()
    {
        var release = Release("third quarter 2026", "second");
        var quarter = new DateOnly(2026, 7, 1);
        Observe(
            Series(release, "A191RL1Q225SBEA", "Q"),
            (quarter.AddMonths(-3), 1m, OlderRelease.AddDays(-1)),
            (quarter, 2m, OlderRelease)
        );

        var row = (await Load(release, LastRelease))[LastRelease];
        row.Status.Should().Be(ReleaseValueStatus.Pending);
        row.Readings.Should().ContainSingle().Which.Previous.Should().Be(2m);
    }

    // Periods stored together say nothing about which of them the release published, and neither does one alone.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BulkImport_WithoutAStatedPeriod_IsPending(bool withThePeriodBefore)
    {
        var release = Release();
        var series = Series(release, "CPIAUCSL");
        if (withThePeriodBefore)
            Observe(series, (Before, 1m, LastRelease));
        Observe(series, (Newest, 2m, LastRelease));

        var row = (await Load(release, LastRelease))[LastRelease];

        row.Status.Should().Be(ReleaseValueStatus.Pending);
        var reading = row.Readings.Should().ContainSingle().Subject;
        reading.Actual.Should().BeNull();
        reading.Previous.Should().Be(2m);
    }

    [Fact]
    public async Task AReleaseWithoutSeries_StillStatesTheStatusOfEachRow()
    {
        var release = Release();

        var rows = await Load(release, OlderRelease, LastRelease, NextRelease);

        rows[OlderRelease].Status.Should().Be(ReleaseValueStatus.Past);
        rows[LastRelease].Status.Should().Be(ReleaseValueStatus.Released);
        rows[NextRelease].Status.Should().Be(ReleaseValueStatus.Upcoming);
        rows.Values.Should().OnlyContain(row => row.Readings.Count == 0);
    }

    // The target range and the overnight rate are daily levels that take the decided value the day after the decision, so
    // the newest stored level is the old rate on the day itself.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public async Task ADecidedRate_IsTheFirstLevelAfterTheDecision(int daysStoredSince, bool stated)
    {
        var release = Release();
        var target = Series(release, "DFEDTARU", "D");
        for (var day = -3; day <= daysStoredSince; day++)
            Observe(
                target,
                (LastRelease.AddDays(day), day > 0 ? 3.5m : 3.75m, LastRelease.AddDays(day))
            );

        var row = (await Load(release, LastRelease))[LastRelease];

        row.Status.Should().Be(stated ? ReleaseValueStatus.Released : ReleaseValueStatus.Pending);
        var reading = row.Readings.Should().ContainSingle().Subject;
        reading.Actual.Should().Be(stated ? 3.5m : (decimal?)null);
        reading.ActualDate.Should().Be(stated ? LastRelease.AddDays(1) : (DateOnly?)null);
        reading.Previous.Should().Be(3.75m);
        reading.PreviousDate.Should().Be(LastRelease);
    }

    [Fact]
    public async Task AChangeBetweenMeetings_LeavesTheDecisionRowAsDecided()
    {
        var release = Release();
        var target = Series(release, "DFEDTARU", "D");
        for (var day = -3; day <= 4; day++)
            Observe(
                target,
                (
                    LastRelease.AddDays(day),
                    day > 2 ? 3m
                    : day > 0 ? 3.5m
                    : 3.75m,
                    LastRelease.AddDays(day)
                )
            );

        var rows = await Load(release, LastRelease, NextRelease);

        var decided = rows[LastRelease].Readings.Should().ContainSingle().Subject;
        decided.Actual.Should().Be(3.5m);
        decided.ActualDate.Should().Be(LastRelease.AddDays(1));
        decided.Previous.Should().Be(3.75m);
        rows[NextRelease].Readings.Should().ContainSingle().Which.Previous.Should().Be(3m);
    }

    private FredRelease Release(string lastPeriod = null, string lastStage = null)
    {
        var release = new FredRelease { Name = "Release", Importance = FredReleaseImportance.High };
        _context.Add(release);
        foreach (var date in new[] { OlderRelease, LastRelease, NextRelease })
            _context.Add(
                new FredReleaseDate
                {
                    FredRelease = release,
                    Date = date,
                    ReferencePeriod = date == LastRelease ? lastPeriod : null,
                    ReleaseStage = date == LastRelease ? lastStage : null,
                }
            );
        return release;
    }

    private FredSeries Series(FredRelease release, string seriesId, string frequency = "M")
    {
        var series = new FredSeries
        {
            SeriesId = seriesId,
            Title = seriesId,
            Frequency = frequency,
            FredRelease = release,
        };
        _context.Add(series);
        return series;
    }

    private void Observe(
        FredSeries series,
        params (DateOnly Date, decimal Value, DateOnly FirstStored)[] observations
    ) =>
        _context.AddRange(
            observations.Select(o => new FredObservation
            {
                FredSeries = series,
                Date = o.Date,
                Value = o.Value,
                CreationTime = o.FirstStored.ToDateTime(new TimeOnly(13, 0), DateTimeKind.Utc),
            })
        );

    private async Task<Dictionary<DateOnly, ReleaseRowValues>> Load(
        FredRelease release,
        params DateOnly[] dates
    )
    {
        await _context.SaveChangesAsync();
        var rows = await ReleaseValuesLoader.Load(
            new FredSeriesRepository(_context),
            new FredObservationRepository(_context),
            new FredReleaseDateRepository(_context),
            dates.Select(date => (release.Id, date))
        );
        return rows.ToDictionary(row => row.Key.Date, row => row.Value);
    }
}
