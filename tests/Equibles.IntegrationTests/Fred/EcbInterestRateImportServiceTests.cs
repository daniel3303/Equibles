using System.Net;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Ecb;
using Equibles.Fred.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

/// <summary>
/// Recorded ECB Data Portal SDMX-JSON answers across FM (3 euro-area policy rates), EST (€STR), YC (6 AAA euro-area
/// government spot rates) and IRS (27 EU member-state 10-year convergence bond yields).
/// </summary>
public class EcbInterestRateImportServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly FredSeriesRepository _seriesRepo;
    private readonly FredObservationRepository _observationRepo;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ErrorReporter _errorReporter;
    private readonly EcbInterestRateImportService _sut;
    private readonly List<Uri> _requested = [];
    private readonly FixedTime _time = new(Now);

    private Func<Uri, HttpResponseMessage> _responder;
    private string _fm = Fixture("ecb-fm-2022-07.json");
    private string _est = Fixture("ecb-est-2026-12-25.json");
    private string _yc = Fixture("ecb-yc-2021-12.json");
    private string _irs = Fixture("ecb-irs-2026-12-25.json");

    public EcbInterestRateImportServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(new FredModuleConfiguration());
        _seriesRepo = new FredSeriesRepository(_dbContext);
        _observationRepo = new FredObservationRepository(_dbContext);
        _scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(FredSeriesRepository), _seriesRepo),
            (typeof(FredObservationRepository), _observationRepo)
        );
        _errorReporter = Substitute.For<ErrorReporter>(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<ErrorReporter>>()
        );
        _responder = DefaultAnswer;
        var httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory
            .CreateClient(EcbInterestRateImportService.ClientName)
            .Returns(_ => new HttpClient(
                new DelegateHandler(uri =>
                {
                    _requested.Add(uri);
                    return _responder(uri);
                })
            ));
        _sut = new EcbInterestRateImportService(
            _scopeFactory,
            httpFactory,
            Substitute.For<ILogger<EcbInterestRateImportService>>(),
            _errorReporter,
            _time
        );
    }

    public void Dispose() => _dbContext.Dispose();

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", name));

    private HttpResponseMessage DefaultAnswer(Uri uri)
    {
        var path = uri.AbsolutePath;
        var body =
            path.Contains("/service/data/FM/", StringComparison.Ordinal) ? _fm
            : path.Contains("/service/data/EST/", StringComparison.Ordinal) ? _est
            : path.Contains("/service/data/YC/", StringComparison.Ordinal) ? _yc
            : path.Contains("/service/data/IRS/", StringComparison.Ordinal) ? _irs
            : throw new InvalidOperationException($"Unexpected ECB address {uri}");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private Task<List<FredObservation>> Observations(string seriesId) =>
        _observationRepo
            .GetAll()
            .Where(o => o.FredSeries.SeriesId == seriesId)
            .OrderBy(o => o.Date)
            .ToListAsync(CancellationToken.None);

    [Fact]
    public async Task Import_StoresAllThirtySevenSeriesWithNormalizedMetadataAndSearchableCountryTitles()
    {
        await _sut.Import(CancellationToken.None);

        var series = await _dbContext.Set<FredSeries>().ToListAsync(CancellationToken.None);
        series.Should().HaveCount(37);
        series
            .Should()
            .OnlyContain(s =>
                s.Source == IndicatorSource.Ecb
                && s.Category == FredSeriesCategory.InterestRates
                && s.Units == "Percent"
                && s.SeasonalAdjustment == "NSA"
                && !s.Discontinued
                && s.SeriesId == "ECB-" + s.SourceKey
                && s.LastUpdated == Now.UtcDateTime
            );

        // 10 euro-area series (3 FM + 1 EST + 6 YC), all normalized to stored Frequency = "D".
        var euroArea = series.Where(s => s.CountryCode == "EZ").ToList();
        euroArea.Should().HaveCount(10);
        euroArea.Should().OnlyContain(s => s.Frequency == "D");
        euroArea
            .Select(s => s.SeriesId)
            .Should()
            .Contain([
                "ECB-FM.D.U2.EUR.4F.KR.DFR.LEV",
                "ECB-FM.D.U2.EUR.4F.KR.MRR_RT.LEV",
                "ECB-FM.D.U2.EUR.4F.KR.MLFR.LEV",
                "ECB-EST.B.EU000A2X2A25.WT",
                "ECB-YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_2Y",
                "ECB-YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_3Y",
                "ECB-YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_5Y",
                "ECB-YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_7Y",
                "ECB-YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_10Y",
                "ECB-YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_30Y",
            ]);

        // 27 EU member-state 10-year convergence bond yields, stored monthly on ISO-2 country codes.
        var national = series.Where(s => s.CountryCode != "EZ").ToList();
        national.Should().HaveCount(27);
        national.Should().OnlyContain(s => s.Frequency == "M" && s.CountryCode.Length == 2);
        national
            .Select(s => s.CountryCode)
            .Should()
            .BeEquivalentTo([
                "AT",
                "BE",
                "BG",
                "CY",
                "CZ",
                "DE",
                "DK",
                "EE",
                "ES",
                "FI",
                "FR",
                "GR",
                "HR",
                "HU",
                "IE",
                "IT",
                "LT",
                "LU",
                "LV",
                "MT",
                "NL",
                "PL",
                "PT",
                "RO",
                "SE",
                "SI",
                "SK",
            ]);

        // Negative, zero and full-precision values are preserved without synthesizing weekends.
        (await Observations("ECB-FM.D.U2.EUR.4F.KR.DFR.LEV"))
            .Select(o => (o.Date, o.Value))
            .Should()
            .Equal(
                (new DateOnly(2022, 7, 26), -0.5m),
                (new DateOnly(2022, 7, 27), 0m),
                (new DateOnly(2022, 7, 28), 0m)
            );
        (await Observations("ECB-EST.B.EU000A2X2A25.WT"))[^1]
            .Should()
            .BeEquivalentTo(new { Date = new DateOnly(2026, 12, 23), Value = (decimal?)2.697m });
        var yc2Y = await Observations("ECB-YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_2Y");
        yc2Y.Select(o => o.Date)
            .Should()
            .Equal(
                new DateOnly(2021, 12, 23),
                new DateOnly(2021, 12, 24),
                new DateOnly(2021, 12, 27),
                new DateOnly(2021, 12, 28)
            );
        yc2Y[0].Value.Should().Be(-0.7059900726584725m);

        // Bulgaria's active EUR series holds only its EUR months (1st of month), never pre-2026 BGN months.
        (await Observations("ECB-IRS.M.BG.L.L40.CI.0000.EUR.N.Z"))
            .Select(o => (o.Date, o.Value))
            .Should()
            .Equal(
                (new DateOnly(2026, 9, 1), 4.09m),
                (new DateOnly(2026, 10, 1), 4.09m),
                (new DateOnly(2026, 11, 1), 4.09m)
            );

        // Repository search resolves national series by country name in Title.
        (
            await _seriesRepo
                .Search("Germany 10-year bond yield")
                .Select(s => s.SeriesId)
                .ToListAsync()
        )
            .Should()
            .Contain("ECB-IRS.M.DE.L.L40.CI.0000.EUR.N.Z");
        (await _seriesRepo.Search("Poland convergence yield").Select(s => s.SeriesId).ToListAsync())
            .Should()
            .Contain("ECB-IRS.M.PL.L.L40.CI.0000.PLN.N.Z");
    }

    [Fact]
    public async Task Import_FetchesFullHistoryOnce_ThenRefreshesOverlappingWindowsIdempotently()
    {
        await _sut.Import(CancellationToken.None);
        var initialRequests = _requested.Select(u => u.ToString()).ToList();
        var snapshotBefore = await _observationRepo
            .GetAll()
            .OrderBy(o => o.FredSeries.SeriesId)
            .ThenBy(o => o.Date)
            .Select(o => new
            {
                o.FredSeries.SeriesId,
                o.Date,
                o.Value,
            })
            .ToListAsync(CancellationToken.None);

        _requested.Clear();
        await _sut.Import(CancellationToken.None);

        initialRequests.Should().HaveCount(4);
        initialRequests
            .Should()
            .OnlyContain(url => !url.Contains("startPeriod=", StringComparison.Ordinal));

        _requested.Should().HaveCount(4);
        _requested
            .Select(u => u.Query)
            .Should()
            .Contain([
                "?format=jsondata&startPeriod=2022-06-27",
                "?format=jsondata&startPeriod=2026-11-22",
                "?format=jsondata&startPeriod=2021-11-27",
                "?format=jsondata&startPeriod=2026-05",
            ]);

        var snapshotAfter = await _observationRepo
            .GetAll()
            .OrderBy(o => o.FredSeries.SeriesId)
            .ThenBy(o => o.Date)
            .Select(o => new
            {
                o.FredSeries.SeriesId,
                o.Date,
                o.Value,
            })
            .ToListAsync(CancellationToken.None);
        snapshotAfter.Should().Equal(snapshotBefore);
    }

    [Fact]
    public async Task Import_RevisesValuesAndClearsWithdrawnObservationsUpdatingBoundsInOneSave()
    {
        await _sut.Import(CancellationToken.None);

        // Revise 2026-12-22 from 2.446 to 2.500 and withdraw 2026-12-23 to null.
        _est = """
            {"dataSets":[{"series":{"0:0:0":{"attributes":[0,0],"observations":{"0":[2.445],"1":[2.5],"2":[null]}}}}],
             "structure":{
               "dimensions":{
                 "series":[{"id":"FREQ","values":[{"id":"B"}]},
                   {"id":"BENCHMARK_ITEM","values":[{"id":"EU000A2X2A25"}]},
                   {"id":"DATA_TYPE_EST","values":[{"id":"WT"}]}],
                 "observation":[{"id":"TIME_PERIOD","values":[{"id":"2026-12-21"},{"id":"2026-12-22"},{"id":"2026-12-23"}]}]},
               "attributes":{"series":[
                 {"id":"UNIT_MEASURE","values":[{"id":"PC"}]},
                 {"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}
            """;

        await _sut.Import(CancellationToken.None);

        var estSeries = await _seriesRepo
            .GetBySeriesId("ECB-EST.B.EU000A2X2A25.WT")
            .SingleAsync(CancellationToken.None);
        estSeries.ObservationStart.Should().Be(new DateOnly(2026, 12, 21));
        estSeries.ObservationEnd.Should().Be(new DateOnly(2026, 12, 22));
        estSeries.Discontinued.Should().BeFalse();

        (await Observations("ECB-EST.B.EU000A2X2A25.WT"))
            .Select(o => (o.Date, o.Value))
            .Should()
            .Equal(
                (new DateOnly(2026, 12, 21), 2.445m),
                (new DateOnly(2026, 12, 22), 2.5m),
                (new DateOnly(2026, 12, 23), null)
            );
    }

    [Fact]
    public async Task Import_IsolatesFailingOrEmptyDataflowsAndLeavesExistingSeriesActive()
    {
        // First cycle: YC serves an outage HTML page; FM, EST and IRS still import (3 + 1 + 27 = 31 series).
        _yc = "<html>503 Service Unavailable</html>";
        await _sut.Import(CancellationToken.None);

        (await _dbContext.Set<FredSeries>().CountAsync(CancellationToken.None)).Should().Be(31);
        await _errorReporter
            .Received(1)
            .Report(
                ErrorSource.FredScraper,
                "EcbInterestRateImport.ImportDataflow",
                Arg.Any<InvalidDataException>(),
                "dataflow: YC"
            );

        // Second cycle: YC recovers, while FM fails over HTTP 503 and EST answers an empty window; FM and EST stay active.
        _yc = Fixture("ecb-yc-2026-12-25.json");
        _est = "";
        _responder = uri =>
            uri.AbsolutePath.Contains("/service/data/FM/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : DefaultAnswer(uri);

        await _sut.Import(CancellationToken.None);

        var allSeries = await _dbContext.Set<FredSeries>().ToListAsync(CancellationToken.None);
        allSeries.Should().HaveCount(37);
        allSeries.Should().OnlyContain(s => !s.Discontinued);
        (await Observations("ECB-FM.D.U2.EUR.4F.KR.DFR.LEV")).Should().HaveCount(3);
        (await Observations("ECB-EST.B.EU000A2X2A25.WT")).Should().HaveCount(3);
        (await Observations("ECB-YC.B.U2.EUR.4F.G_N_A.SV_C_YM.SR_10Y")).Should().HaveCount(3);
    }

    [Fact]
    public async Task Coexistence_ExchangeRateRefreshLeavesAllThirtySevenInterestRateSeriesActiveAndUntouched()
    {
        await _sut.Import(CancellationToken.None);

        var fxHttpFactory = Substitute.For<IHttpClientFactory>();
        fxHttpFactory
            .CreateClient(EcbExchangeRateImportService.ClientName)
            .Returns(_ => new HttpClient(
                new DelegateHandler(uri =>
                {
                    var query = uri.PathAndQuery;
                    var body =
                        query.Contains("lastNObservations", StringComparison.Ordinal)
                            ? Fixture("ecb-exr-list-2026-12-06.json")
                        : query.Contains("/D..EUR.SP00.A", StringComparison.Ordinal)
                            ? Fixture("ecb-exr-window-2026-11-23.json")
                        : query.Contains("/D.PLN.EUR.SP00.A", StringComparison.Ordinal)
                            ? Fixture("ecb-exr-pln-1999-12.json")
                        : "";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body),
                    };
                })
            ));
        var fxImporter = new EcbExchangeRateImportService(
            _scopeFactory,
            fxHttpFactory,
            Substitute.For<ILogger<EcbExchangeRateImportService>>(),
            _errorReporter
        );

        // Run FX import twice (initial list+history, then window refresh) while the 37 interest-rate series live in DB.
        await fxImporter.Import(CancellationToken.None);
        await fxImporter.Import(CancellationToken.None);

        var allEcbSeries = await _dbContext
            .Set<FredSeries>()
            .Where(s => s.Source == IndicatorSource.Ecb)
            .ToListAsync(CancellationToken.None);
        allEcbSeries.Should().HaveCount(37 + 44);

        var interestRates = allEcbSeries
            .Where(s => s.Category == FredSeriesCategory.InterestRates)
            .ToList();
        interestRates.Should().HaveCount(37);
        interestRates.Should().OnlyContain(s => !s.Discontinued && s.Units == "Percent");

        var exchangeRates = allEcbSeries
            .Where(s => s.Category == FredSeriesCategory.ExchangeRates)
            .ToList();
        exchangeRates.Should().HaveCount(44);
        exchangeRates.Count(s => !s.Discontinued).Should().Be(29);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class DelegateHandler(Func<Uri, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(responder(request.RequestUri!));
    }
}
