using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Extensions;
using Equibles.Fred.HostedService.NewYorkFed;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.HostedService.UsSchedules;
using Equibles.Fred.Repositories;
using Equibles.Fred.Repositories.Releases;
using Equibles.Integrations.Fred.Contracts;
using Equibles.Integrations.Fred.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

[Collection(ParadeDbCollection.Name)]
public sealed class NewYorkFedNowcastImportTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private static readonly DateOnly Advance = new(2027, 1, 28);
    private static readonly DateOnly Second = new(2027, 2, 25);
    private static readonly DateOnly Unstaged = new(2027, 4, 29);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Import_RecordedWorkbook_OnlyDisplaysOnAdvanceAndDeduplicatesOnRetry()
    {
        await using var db = fixture.CreateDbContext();
        var release = await SeedRelease(db);
        using var handler = new WorkbookHandler(Fixture());
        await Import(handler, new DateTimeOffset(2027, 1, 2, 15, 0, 0, TimeSpan.Zero));

        var firstCount = await db.Set<FredForwardFigure>().CountAsync();
        firstCount.Should().BeGreaterThan(1);
        await Import(handler, new DateTimeOffset(2027, 1, 3, 15, 0, 0, TimeSpan.Zero));
        (await db.Set<FredForwardFigure>().CountAsync()).Should().Be(firstCount);
        handler.Requests.Should().Be(2);

        var stored = await db.Set<FredForwardFigure>().AsNoTracking().ToListAsync();
        stored.Should().OnlyContain(f => f.AnnouncementDate == Advance);
        stored
            .Where(f => f.PublishedOn < new DateOnly(2027, 1, 1))
            .Should()
            .OnlyContain(f => f.Retrospective);

        var rows = await Load(db, release.Id);
        var nowcast = rows[(release.Id, Advance)].ForwardFigures.Should().ContainSingle().Which;
        nowcast.Value.Should().Be(2.95m);
        nowcast.Measure.Should().Be(ForwardFigureMeasure.AnnualizedQuarterOverQuarterPercent);
        nowcast.PublishedOn.Should().Be(new DateOnly(2027, 1, 1));
        nowcast.MatchesSeriesMeasureAndUnits.Should().BeTrue();
        rows[(release.Id, Second)].ForwardFigures.Should().BeEmpty();
        rows[(release.Id, Unstaged)].ForwardFigures.Should().BeEmpty();
    }

    [Theory]
    [InlineData(4, 59, false)]
    [InlineData(5, 0, true)]
    public async Task Import_CurrentVintageAtTheEasternCutoff_KeepsOnlyPreReleaseEvidence(
        int utcHour,
        int utcMinute,
        bool retrospective
    )
    {
        await using var db = fixture.CreateDbContext();
        var release = await SeedRelease(db, "SA");
        using var handler = new WorkbookHandler(
            ChangePart("xl/worksheets/sheet2.xml", "<v>46388</v>", "<v>46414</v>")
        );
        await Import(
            handler,
            new DateTimeOffset(2027, 1, 28, utcHour, utcMinute, 0, TimeSpan.Zero)
        );

        var stored = await db.Set<FredForwardFigure>()
            .SingleAsync(f => f.PublishedOn == new DateOnly(2027, 1, 27));
        stored.Retrospective.Should().Be(retrospective);
        stored.MatchesSeriesMeasureAndUnits.Should().BeFalse();
        var rows = await Load(db, release.Id);
        rows[(release.Id, Advance)].ForwardFigures.Should().HaveCount(retrospective ? 0 : 1);
    }

    [Fact]
    public async Task Import_ChangedHeader_RefusesTheWholeWorkbook()
    {
        await using var db = fixture.CreateDbContext();
        await SeedRelease(db);
        using var handler = new WorkbookHandler(
            ChangePart("xl/sharedStrings.xml", "Forecast Date", "Projection Date")
        );

        var import = () => Import(handler, new DateTimeOffset(2027, 1, 2, 15, 0, 0, TimeSpan.Zero));
        await import
            .Should()
            .ThrowAsync<InvalidDataException>()
            .WithMessage("*Forecast Date header*");
        (await db.Set<FredForwardFigure>().CountAsync()).Should().Be(0);
        handler.Requests.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refresh_CalendarFailsOrStartsAfterAdvance_KeepsStageAndNowcast(
        bool unavailable
    )
    {
        await using var db = fixture.CreateDbContext();
        var release = await SeedRelease(db);
        using var workbook = new WorkbookHandler(Fixture());
        var now = new DateTimeOffset(2027, 1, 2, 15, 0, 0, TimeSpan.Zero);
        await Import(workbook, now);

        var bea = Encoding.UTF8.GetString(UsScheduleHttp.BeaCalendar());
        var afterAdvance = bea.IndexOf("DTSTART:20270225T133000Z", StringComparison.Ordinal);
        var firstEvent = bea.LastIndexOf("BEGIN:VEVENT", afterAdvance, StringComparison.Ordinal);
        var trimmed = Encoding.UTF8.GetBytes(
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + bea[firstEvent..]
        );
        BeaGdpReleaseSchedule
            .Parse(Encoding.UTF8.GetString(trimmed))
            .EarliestEvent.Should()
            .Be(Second);
        await RefreshCalendar(db, new Clock(now), unavailable ? null : trimmed);

        var row = await db.Set<FredReleaseDate>()
            .AsNoTracking()
            .SingleAsync(date => date.FredReleaseId == release.Id && date.Date == Advance);
        row.ReleaseStage.Should().Be(FredReleaseDate.AdvanceStage);
        row.ReferencePeriod.Should().Be("fourth quarter 2026");
        var added = await db.Set<FredReleaseDate>()
            .AsNoTracking()
            .SingleAsync(date =>
                date.FredReleaseId == release.Id && date.Date == new DateOnly(2027, 3, 31)
            );
        added.ReleaseStage.Should().Be(unavailable ? null : "third");
        var rows = await Load(db, release.Id);
        rows[(release.Id, Advance)]
            .ForwardFigures.Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(2.95m);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.OK)]
    public async Task Worker_RefusedDownload_StoresNothingAndDoublesTheRetryDelay(
        HttpStatusCode status
    )
    {
        await using var db = fixture.CreateDbContext();
        await SeedRelease(db);
        var body = status == HttpStatusCode.OK ? "<html>Sign in</html>"u8.ToArray() : Fixture();
        using var handler = new WorkbookHandler(
            body,
            status,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = new ManualTimeProvider();
        var secondWait = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        clock.OnWait = () =>
        {
            if (clock.Waits.Count == 2)
            {
                timeout.Cancel();
                secondWait.TrySetResult();
            }
        };
        await using var services = Services(handler, clock);
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        using var worker = new NewYorkFedNowcastWorker(
            NullLogger<NewYorkFedNowcastWorker>.Instance,
            scopeFactory,
            new ErrorReporter(scopeFactory, NullLogger<ErrorReporter>.Instance),
            clock
        );

        await worker.StartAsync(timeout.Token);
        await secondWait.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await worker.StopAsync(CancellationToken.None);

        handler.Requests.Should().Be(2);
        clock.Waits.Should().Equal(TimeSpan.FromHours(1), TimeSpan.FromHours(2));
        (await db.Set<FredForwardFigure>().CountAsync()).Should().Be(0);
    }

    private static Task RefreshCalendar(
        EquiblesFinancialDbContext db,
        TimeProvider clock,
        byte[] subscription
    )
    {
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(FredReleaseRepository), new FredReleaseRepository(db)),
            (typeof(FredReleaseDateRepository), new FredReleaseDateRepository(db)),
            (typeof(FredSeriesRepository), new FredSeriesRepository(db))
        );
        var reporter = new ErrorReporter(scopeFactory, NullLogger<ErrorReporter>.Instance);
        var fred = Substitute.For<IFredClient>();
        fred.GetReleaseDates(53, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<bool>())
            .Returns(new List<FredReleaseDateRecord>());
        var schedules = new UsReleaseScheduleReader(
            [new BeaReleaseSchedule()],
            UsScheduleHttp.Factory(uri =>
                uri.Host switch
                {
                    "apps.bea.gov" => File.ReadAllBytes(
                        FixturePath("us-schedule-bea-2026-12-22.json")
                    ),
                    "www.bea.gov" => subscription,
                    _ => null,
                }
            ),
            NullLogger<UsReleaseScheduleReader>.Instance,
            reporter
        );
        return new FredReleaseCalendarImportService(
            scopeFactory,
            NullLogger<FredReleaseCalendarImportService>.Instance,
            fred,
            schedules,
            reporter,
            clock
        ).Import(CancellationToken.None);
    }

    private static async Task<FredRelease> SeedRelease(
        EquiblesFinancialDbContext db,
        string seasonalAdjustment = "SAAR"
    )
    {
        var schedule = BeaGdpReleaseSchedule.Parse(
            Encoding.UTF8.GetString(UsScheduleHttp.BeaCalendar())
        );
        var release = new FredRelease { ReleaseId = 53, Name = "Gross Domestic Product" };
        db.Add(
            new FredSeries
            {
                SeriesId = NewYorkFedNowcastImportService.SeriesId,
                Title = "Real Gross Domestic Product",
                FredRelease = release,
                Units = NewYorkFedNowcastImportService.SeriesUnits,
                Frequency = "Q",
                SeasonalAdjustment = seasonalAdjustment,
            }
        );
        foreach (var date in new[] { Advance, Second, Unstaged })
        {
            var estimate = schedule.Estimates[date];
            db.Add(
                new FredReleaseDate
                {
                    FredRelease = release,
                    Date = date,
                    ReferencePeriod = date == Unstaged ? null : estimate.ReferencePeriod,
                    ReleaseStage = date == Unstaged ? null : estimate.Stage,
                }
            );
        }
        await db.SaveChangesAsync();
        return release;
    }

    private async Task Import(WorkbookHandler handler, DateTimeOffset now)
    {
        await using var services = Services(handler, new Clock(now));
        await using var scope = services.CreateAsyncScope();
        var importer = scope.ServiceProvider.GetRequiredService<NewYorkFedNowcastImportService>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await importer.Import(timeout.Token);
    }

    private ServiceProvider Services(WorkbookHandler handler, TimeProvider clock)
    {
        var clients = Substitute.For<IHttpClientFactory>();
        clients
            .CreateClient(NewYorkFedNowcastImportService.ClientName)
            .Returns(_ => new HttpClient(handler, disposeHandler: false));
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton(clients)
            .AddSingleton(clock)
            .AddScoped(_ => fixture.CreateDbContext())
            .AddScoped<FredSeriesRepository>()
            .AddScoped<FredReleaseDateRepository>()
            .AddScoped<NewYorkFedNowcastImportService>()
            .AddFredForwardFigures()
            .BuildServiceProvider(validateScopes: true);
    }

    private static Task<IReadOnlyDictionary<(Guid, DateOnly), ReleaseRowValues>> Load(
        EquiblesFinancialDbContext db,
        Guid releaseId
    ) =>
        ReleaseValuesLoader.Load(
            new FredSeriesRepository(db),
            new FredObservationRepository(db),
            new FredReleaseDateRepository(db),
            [(releaseId, Advance), (releaseId, Second), (releaseId, Unstaged)]
        );

    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", name);

    private static byte[] Fixture() => File.ReadAllBytes(FixturePath("ny-fed-staff-nowcast.xlsx"));

    private static byte[] ChangePart(string name, string before, string after)
    {
        using var workbook = new MemoryStream();
        workbook.Write(Fixture());
        using (var zip = new ZipArchive(workbook, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry(name);
            string body;
            using (var input = new StreamReader(entry.Open()))
                body = input.ReadToEnd();
            body.Should().Contain(before);
            entry.Delete();
            using var output = new StreamWriter(zip.CreateEntry(name).Open());
            output.Write(body.Replace(before, after, StringComparison.Ordinal));
        }
        return workbook.ToArray();
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class WorkbookHandler(
        byte[] workbook,
        HttpStatusCode status = HttpStatusCode.OK,
        string mediaType = "application/octet-stream"
    ) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            request.RequestUri.Should().Be(NewYorkFedNowcastWorkbook.StaffNowcast);
            Requests++;
            var content = new ByteArrayContent(workbook);
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }
}
