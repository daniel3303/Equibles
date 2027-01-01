using System.Data.Common;
using Equibles.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Extensions;
using Equibles.Fred.HostedService.Models;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.Repositories;
using Equibles.Fred.Repositories.Releases;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.IntegrationTests.Fred;

[Collection(ParadeDbCollection.Name)]
public sealed class FredForwardFigureTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly Announcement = new(2026, 3, 10);
    private static readonly DateOnly Target = new(2026, 2, 1);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Write_ConcurrentIdenticalUnstagedFigures_StoresOne()
    {
        await using var db = fixture.CreateDbContext();
        var series = await SeedRelease(db);
        var input = Figure(series);
        var gate = new ConcurrentSaves();
        await using var services = WriterServices(gate);
        await using var first = services.CreateAsyncScope();
        await using var second = services.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await Task.WhenAll(
            first
                .ServiceProvider.GetRequiredService<IFredForwardFigureWriter>()
                .Write(input, timeout.Token),
            second
                .ServiceProvider.GetRequiredService<IFredForwardFigureWriter>()
                .Write(input, timeout.Token)
        );

        var stored = await db.Set<FredForwardFigure>().AsNoTracking().ToListAsync();
        stored.Should().ContainSingle().Which.Value.Should().Be(input.Value);
    }

    [Fact]
    public async Task Load_CorrectedFigures_KeepEvidenceAndSelectByPublicationThenReadTime()
    {
        await using var db = fixture.CreateDbContext();
        var series = await SeedRelease(db);
        var first = Figure(series) with { Value = 1.1234567890123456789m };
        var revised = first with
        {
            Value = 2m,
            PublishedOn = first.PublishedOn.AddDays(1),
            ReadAt = first.ReadAt.AddDays(1),
            EvidenceFingerprint = "b",
        };
        var newest = revised with
        {
            Value = 3.1234567890123456789012345678m,
            ReadAt = revised.ReadAt.AddHours(1),
            EvidenceFingerprint = "c",
        };
        await Write(
            newest with
            {
                Value = 4m,
                EvidenceFingerprint = "z",
            },
            newest,
            revised,
            first with
            {
                ReadAt = newest.ReadAt.AddHours(1),
            }
        );

        var stored = await db.Set<FredForwardFigure>().AsNoTracking().ToListAsync();
        stored
            .Select(f => f.Value)
            .Should()
            .BeEquivalentTo(new[] { first.Value, revised.Value, newest.Value, 4m });
        var rows = await Load(db, series, Announcement);
        rows[(series.FredReleaseId.Value, Announcement)]
            .ForwardFigures.Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                new ReleaseForwardFigure(
                    series.SeriesId,
                    newest.Kind,
                    newest.Measure,
                    newest.Value,
                    newest.Units,
                    newest.TargetPeriod,
                    newest.ReleaseStage,
                    newest.PublishedOn,
                    newest.MatchesSeriesMeasureAndUnits
                )
            );
    }

    [Theory]
    [InlineData(nameof(ForwardFigureInput.Value))]
    [InlineData(nameof(ForwardFigureInput.Units))]
    [InlineData(nameof(ForwardFigureInput.MatchesSeriesMeasureAndUnits))]
    public async Task Load_CorrectedPayloadWithTheSameEvidence_SelectsTheLaterRead(
        string correctedField
    )
    {
        await using var db = fixture.CreateDbContext();
        var series = await SeedRelease(db);
        var original = Figure(series);
        var correction = original with { ReadAt = original.ReadAt.AddHours(1) };
        correction = correctedField switch
        {
            nameof(ForwardFigureInput.Value) => correction with { Value = 1.5m },
            nameof(ForwardFigureInput.Units) => correction with { Units = "Points" },
            nameof(ForwardFigureInput.MatchesSeriesMeasureAndUnits) => correction with
            {
                MatchesSeriesMeasureAndUnits = false,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(correctedField)),
        };

        await Write(original, correction, correction);

        var stored = await db.Set<FredForwardFigure>().AsNoTracking().ToListAsync();
        stored.Should().HaveCount(2);
        var rows = await Load(db, series, Announcement);
        rows[(series.FredReleaseId.Value, Announcement)]
            .ForwardFigures.Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                new ReleaseForwardFigure(
                    series.SeriesId,
                    correction.Kind,
                    correction.Measure,
                    correction.Value,
                    correction.Units,
                    correction.TargetPeriod,
                    correction.ReleaseStage,
                    correction.PublishedOn,
                    correction.MatchesSeriesMeasureAndUnits
                )
            );
    }

    [Theory]
    [InlineData("US", 8, 4, 30, -1, false, false)]
    [InlineData("US", 8, 5, 0, -1, false, true)]
    [InlineData("US", 8, 5, 30, -1, false, true)]
    [InlineData("US", 9, 3, 30, -1, false, false)]
    [InlineData("US", 9, 4, 30, -1, false, true)]
    [InlineData("CA", 9, 3, 30, -1, false, false)]
    [InlineData("CA", 9, 4, 30, -1, false, true)]
    [InlineData("GB", 9, 0, 0, -1, false, true)]
    [InlineData("GB", 9, 0, 0, 0, false, true)]
    [InlineData("US", 9, 3, 30, 0, false, true)]
    [InlineData("US", 9, 3, 30, 1, false, true)]
    [InlineData("US", 9, 3, 30, -1, true, true)]
    public async Task Write_ReadOrPublishedOnOrAfterLocalCutoff_StoresAsRetrospective(
        string country,
        int day,
        int utcHour,
        int utcMinute,
        int publishedDaysFromRelease,
        bool markedRetrospective,
        bool expectedRetrospective
    )
    {
        await using var db = fixture.CreateDbContext();
        var date = new DateOnly(2026, 3, day);
        var series = await SeedRelease(db, date, countryCode: country);
        var input = Figure(series) with
        {
            AnnouncementDate = date,
            PublishedOn = date.AddDays(publishedDaysFromRelease),
            ReadAt = new DateTimeOffset(2026, 3, day, utcHour, utcMinute, 0, TimeSpan.Zero),
            Retrospective = markedRetrospective,
        };
        await Write(input);

        var stored = await db.Set<FredForwardFigure>().AsNoTracking().SingleAsync();
        stored.Retrospective.Should().Be(expectedRetrospective);
        var rows = await Load(db, series, date);
        rows[(series.FredReleaseId.Value, date)]
            .ForwardFigures.Should()
            .HaveCount(expectedRetrospective ? 0 : 1);
    }

    [Theory]
    [InlineData("February 2026", 12, true)]
    [InlineData("February 2026", 8, false)]
    [InlineData("January 2026", 12, false)]
    [InlineData("February 2026 (revised)", 12, false)]
    [InlineData(null, 12, false)]
    [InlineData(null, 10, true)]
    public async Task Load_ReplacementDate_UsesStatedPeriodAndChecksTheNewCutoff(
        string referencePeriod,
        int replacementDay,
        bool shown
    )
    {
        await using var db = fixture.CreateDbContext();
        var series = await SeedRelease(db, referencePeriod: referencePeriod);
        await Write(Figure(series));
        var original = await db.Set<FredReleaseDate>().SingleAsync();
        db.Remove(original);
        await db.SaveChangesAsync();

        var moved = new DateOnly(2026, 3, replacementDay);
        db.Add(
            new FredReleaseDate
            {
                FredReleaseId = series.FredReleaseId.Value,
                Date = moved,
                ReferencePeriod = referencePeriod,
            }
        );
        await db.SaveChangesAsync();

        var rows = await Load(db, series, moved);
        rows[(series.FredReleaseId.Value, moved)].ForwardFigures.Should().HaveCount(shown ? 1 : 0);
        (await db.Set<FredForwardFigure>().SingleAsync())
            .AnnouncementDate.Should()
            .Be(Announcement);
    }

    [Theory]
    [InlineData(3, 30, true)]
    [InlineData(4, 0, false)]
    public async Task Load_RematchedUnstatedDate_UsesTheNewReadTimeAndAnnouncementDate(
        int utcHour,
        int utcMinute,
        bool shown
    )
    {
        await using var db = fixture.CreateDbContext();
        var series = await SeedRelease(db);
        var original = Figure(series);
        await Write(original);

        var moved = Announcement.AddDays(2);
        var date = await db.Set<FredReleaseDate>().SingleAsync();
        date.Date = moved;
        await db.SaveChangesAsync();

        var rematch = original with
        {
            AnnouncementDate = moved,
            ReadAt = new DateTimeOffset(2026, 3, 12, utcHour, utcMinute, 0, TimeSpan.Zero),
        };
        await Write(rematch);

        var stored = await db.Set<FredForwardFigure>()
            .AsNoTracking()
            .ToDictionaryAsync(f => f.AnnouncementDate);
        stored.Keys.Should().BeEquivalentTo(new[] { Announcement, moved });
        stored[moved].Retrospective.Should().Be(!shown);
        var rows = await Load(db, series, moved);
        rows[(series.FredReleaseId.Value, moved)].ForwardFigures.Should().HaveCount(shown ? 1 : 0);
    }

    [Fact]
    public async Task Load_LaterDateCannotMakeRetrospectiveEvidenceEligible()
    {
        await using var db = fixture.CreateDbContext();
        var series = await SeedRelease(db, referencePeriod: "February 2026");
        await Write(
            Figure(series) with
            {
                ReadAt = new DateTimeOffset(2026, 3, 10, 4, 0, 0, TimeSpan.Zero),
            }
        );
        var moved = Announcement.AddDays(1);
        var date = await db.Set<FredReleaseDate>().SingleAsync();
        date.Date = moved;
        await db.SaveChangesAsync();

        var rows = await Load(db, series, moved);
        rows[(series.FredReleaseId.Value, moved)].ForwardFigures.Should().BeEmpty();
    }

    [Fact]
    public async Task Load_PastAndRecentRows_FetchesFiguresInOneQueryAndKeepsSeriesAndKinds()
    {
        await using var db = fixture.CreateDbContext();
        var headline = await SeedRelease(db);
        var otherSeries = new FredSeries
        {
            SeriesId = "CPILFESL",
            Title = "Core prices",
            FredReleaseId = headline.FredReleaseId,
        };
        var next = Announcement.AddMonths(1);
        db.AddRange(
            otherSeries,
            new FredReleaseDate { Date = next, FredReleaseId = headline.FredReleaseId.Value }
        );
        await db.SaveChangesAsync();
        var first = Figure(headline);
        var otherRelease = await SeedRelease(db, seriesId: "UNRATE");
        await Write(
            first,
            first with
            {
                Kind = ForwardFigureKind.SurveyMedian,
                Value = 4m,
            },
            first with
            {
                FredSeriesId = otherSeries.Id,
                Value = 5m,
            },
            first with
            {
                AnnouncementDate = next,
                TargetPeriod = Target.AddMonths(1),
                Value = 6m,
            },
            Figure(otherRelease) with
            {
                Value = 7m,
            }
        );

        var commandLog = new FigureReadCounter();
        await using var reader = fixture.CreateDbContext(options =>
            options.AddInterceptors(commandLog)
        );
        var firstKey = (headline.FredReleaseId.Value, Announcement);
        var nextKey = (headline.FredReleaseId.Value, next);
        var otherKey = (otherRelease.FredReleaseId.Value, Announcement);
        var rows = await Load(reader, [firstKey, nextKey, otherKey]);
        rows[firstKey].Status.Should().Be(ReleaseValueStatus.Past);
        rows[firstKey].Readings.Should().BeEmpty();
        rows[firstKey]
            .ForwardFigures.Select(f => (f.SeriesId, f.Kind, f.Value))
            .Should()
            .Equal(
                ("CPIAUCSL", ForwardFigureKind.SurveyMedian, 4m),
                ("CPIAUCSL", ForwardFigureKind.Nowcast, first.Value),
                ("CPILFESL", ForwardFigureKind.Nowcast, 5m)
            );
        rows[nextKey].ForwardFigures.Should().ContainSingle().Which.Value.Should().Be(6m);
        rows[otherKey].ForwardFigures.Should().ContainSingle().Which.Value.Should().Be(7m);
        commandLog.Reads.Should().Be(1);
    }

    private static async Task<FredSeries> SeedRelease(
        EquiblesFinancialDbContext db,
        DateOnly? date = null,
        string referencePeriod = null,
        string countryCode = "US",
        string seriesId = "CPIAUCSL"
    )
    {
        var release = new FredRelease { Name = "Economic release", CountryCode = countryCode };
        var series = new FredSeries
        {
            SeriesId = seriesId,
            Title = seriesId,
            FredRelease = release,
        };
        db.AddRange(
            series,
            new FredReleaseDate
            {
                FredRelease = release,
                Date = date ?? Announcement,
                ReferencePeriod = referencePeriod,
            }
        );
        await db.SaveChangesAsync();
        return series;
    }

    private static ForwardFigureInput Figure(FredSeries series) =>
        new(
            series.FredReleaseId.Value,
            series.Id,
            Target,
            null,
            ForwardFigureKind.Nowcast,
            "test-source",
            ForwardFigureMeasure.Level,
            1.25m,
            "Index",
            true,
            new DateOnly(2026, 3, 6),
            new DateTimeOffset(2026, 3, 8, 5, 30, 0, TimeSpan.Zero),
            Announcement,
            "a"
        );

    private static Task<IReadOnlyDictionary<(Guid, DateOnly), ReleaseRowValues>> Load(
        EquiblesFinancialDbContext db,
        FredSeries series,
        params DateOnly[] dates
    ) => Load(db, dates.Select(date => (series.FredReleaseId.Value, date)));

    private static Task<IReadOnlyDictionary<(Guid, DateOnly), ReleaseRowValues>> Load(
        EquiblesFinancialDbContext db,
        IEnumerable<(Guid, DateOnly)> rows
    ) =>
        ReleaseValuesLoader.Load(
            new FredSeriesRepository(db),
            new FredObservationRepository(db),
            new FredReleaseDateRepository(db),
            rows
        );

    private async Task Write(params ForwardFigureInput[] figures)
    {
        await using var services = WriterServices();
        await using var scope = services.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<IFredForwardFigureWriter>();
        foreach (var figure in figures)
        {
            await writer.Write(figure);
        }
    }

    private ServiceProvider WriterServices(IInterceptor interceptor = null) =>
        new ServiceCollection()
            .AddScoped(_ =>
                interceptor == null
                    ? fixture.CreateDbContext()
                    : fixture.CreateDbContext(options => options.AddInterceptors(interceptor))
            )
            .AddFredForwardFigures()
            .BuildServiceProvider(validateScopes: true);

    private sealed class ConcurrentSaves : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _arrived;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref _arrived) == 2)
                _ready.SetResult();
            await _ready.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class FigureReadCounter : DbCommandInterceptor
    {
        public int Reads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (command.CommandText.Contains("\"FredForwardFigure\"", StringComparison.Ordinal))
                Reads++;
            return new(result);
        }
    }
}
