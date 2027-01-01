using System.Net;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Canada;
using Equibles.Fred.HostedService.Services;
using Equibles.Fred.Repositories;
using Equibles.Integrations.Fred.Contracts;
using Equibles.Integrations.Fred.Models;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

/// <summary>
/// The release calendar reads CreationTime as the day a period's value was first stored, so a revision keeps it and a
/// period stored blank takes the day its value arrives.
/// </summary>
public class ObservationFirstStoredTests : IDisposable
{
    private const string Canadian = "STATCAN-V41690973";
    private static readonly DateTime Stored = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Revised = new(2026, 4, 1);
    private static readonly DateOnly Blank = new(2026, 5, 1);

    private readonly EquiblesFinancialDbContext _dbContext = TestDbContextFactory.Create(
        new FredModuleConfiguration()
    );
    private readonly FredSeriesRepository _seriesRepo;
    private readonly FredObservationRepository _observationRepo;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ErrorReporter _errorReporter = Substitute.For<ErrorReporter>(
        Substitute.For<IServiceScopeFactory>(),
        Substitute.For<ILogger<ErrorReporter>>()
    );
    private readonly IOptions<WorkerOptions> _workerOptions = Options.Create(
        new WorkerOptions { MinSyncDate = new DateTime(2020, 1, 1) }
    );

    public ObservationFirstStoredTests()
    {
        _seriesRepo = new FredSeriesRepository(_dbContext);
        _observationRepo = new FredObservationRepository(_dbContext);
        _scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(FredSeriesRepository), _seriesRepo),
            (typeof(FredObservationRepository), _observationRepo)
        );
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task FredImport_ARevisionKeepsTheDay_ABlankPeriodTakesTheDayItsValueArrives()
    {
        var series = await Seed("CPIAUCSL");
        var client = Substitute.For<IFredClient>();
        client
            .GetObservations(series.SeriesId, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns(
                new List<FredObservationRecord>
                {
                    new() { Date = "2026-04-01", Value = "101.5" },
                    new() { Date = "2026-05-01", Value = "102" },
                }
            );
        var sut = new FredImportService(
            _scopeFactory,
            Substitute.For<ILogger<FredImportService>>(),
            client,
            _workerOptions,
            _errorReporter
        );

        await sut.ImportRecent(series, CancellationToken.None);

        await AssertFirstStored(series);
    }

    [Fact]
    public async Task CanadianImport_ARevisionKeepsTheDay_ABlankPeriodTakesTheDayItsValueArrives()
    {
        var series = await Seed(Canadian);
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory
            .CreateClient(Arg.Any<string>())
            .Returns(_ => new HttpClient(
                new BodyHandler(
                    """
                    [{"status":"SUCCESS","object":{"vectorId":41690973,"vectorDataPoint":[
                      {"refPer":"2026-04-01","value":101.5},{"refPer":"2026-05-01","value":102}]}}]
                    """
                )
            ));
        var sut = new CanadianIndicatorImportService(
            _scopeFactory,
            httpFactory,
            Substitute.For<ILogger<CanadianIndicatorImportService>>(),
            _workerOptions,
            _errorReporter
        );

        await sut.Import(CancellationToken.None);

        await AssertFirstStored(series);
    }

    private async Task<FredSeries> Seed(string seriesId)
    {
        var series = new FredSeries
        {
            SeriesId = seriesId,
            Title = seriesId,
            ObservationEnd = Blank,
        };
        _dbContext.Add(series);
        _dbContext.AddRange(
            new FredObservation
            {
                FredSeries = series,
                Date = Revised,
                Value = 100m,
                CreationTime = Stored,
            },
            new FredObservation
            {
                FredSeries = series,
                Date = Blank,
                CreationTime = Stored,
            }
        );
        await _dbContext.SaveChangesAsync(CancellationToken.None);
        return series;
    }

    private async Task AssertFirstStored(FredSeries series)
    {
        var observations = await _observationRepo
            .GetBySeries(series)
            .ToDictionaryAsync(o => o.Date, CancellationToken.None);
        observations[Revised].Value.Should().Be(101.5m);
        observations[Revised].CreationTime.Should().Be(Stored);
        observations[Blank].Value.Should().Be(102m);
        observations[Blank].CreationTime.Should().BeAfter(Stored);
    }

    private sealed class BodyHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
            );
    }
}
