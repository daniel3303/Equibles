using System.Net;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Equibles.Fred.HostedService.Ecb;
using Equibles.Fred.Repositories;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

/// <summary>
/// The ECB's answers as served on 2026-12-06: the list of 44 rates, a December 1999 history of the zloty with a
/// holiday, and a window of the 29 rates still set. A rate's history is read once, then only the window.
/// </summary>
public class EcbExchangeRateImportServiceTests : IDisposable
{
    private const string Zloty = "ECB-EXR.D.PLN.EUR.SP00.A";

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly FredSeriesRepository _seriesRepo;
    private readonly FredObservationRepository _observationRepo;
    private readonly IHttpClientFactory _httpFactory = Substitute.For<IHttpClientFactory>();
    private readonly EcbExchangeRateImportService _sut;
    private readonly List<Uri> _requested = [];
    private string _list = Fixture("ecb-exr-list-2026-12-06.json");
    private string _window = Fixture("ecb-exr-window-2026-11-23.json");
    private string _lev = "";

    public EcbExchangeRateImportServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(new FredModuleConfiguration());
        _seriesRepo = new FredSeriesRepository(_dbContext);
        _observationRepo = new FredObservationRepository(_dbContext);
        _httpFactory
            .CreateClient(EcbExchangeRateImportService.ClientName)
            .Returns(_ => new HttpClient(new AddressHandler(Answer)));
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(FredSeriesRepository), _seriesRepo),
            (typeof(FredObservationRepository), _observationRepo)
        );
        _sut = new EcbExchangeRateImportService(
            scopeFactory,
            _httpFactory,
            Substitute.For<ILogger<EcbExchangeRateImportService>>(),
            Substitute.For<ErrorReporter>(
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            )
        );
    }

    public void Dispose() => _dbContext.Dispose();

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", name));

    // The zloty's history is the December 1999 answer; every other rate's is empty, as the ECB answers a window
    // that holds nothing.
    private string Answer(Uri uri)
    {
        _requested.Add(uri);
        var query = uri.PathAndQuery;
        if (query.Contains("lastNObservations", StringComparison.Ordinal))
            return _list;
        if (query.Contains("/D..EUR.SP00.A", StringComparison.Ordinal))
            return _window;
        if (query.Contains("/D.BGN.EUR.SP00.A", StringComparison.Ordinal))
            return _lev;
        return query.Contains("/D.PLN.EUR.SP00.A", StringComparison.Ordinal)
            ? Fixture("ecb-exr-pln-1999-12.json")
            : "";
    }

    [Fact]
    public async Task Import_StoresEveryListedRateFromTheEcbsOwnMetadata()
    {
        await _sut.Import(CancellationToken.None);

        var series = await _dbContext.Set<FredSeries>().ToListAsync(CancellationToken.None);
        series.Should().HaveCount(44);
        series
            .Should()
            .OnlyContain(s =>
                s.Source == IndicatorSource.Ecb
                && s.CountryCode == "EZ"
                && s.Category == FredSeriesCategory.ExchangeRates
                && s.Frequency == "D"
            );
        var zloty = series.Single(s => s.SeriesId == Zloty);
        zloty.Title.Should().Be("Polish zloty per euro (ECB reference exchange rate)");
        zloty.Units.Should().Be("Polish zloty per euro");
        zloty.SourceKey.Should().Be("EXR.D.PLN.EUR.SP00.A");
        zloty
            .SourceUrl.Should()
            .Be("https://data.ecb.europa.eu/data/datasets/EXR/EXR.D.PLN.EUR.SP00.A");
        series.Select(s => s.SeriesId).Should().Contain(EuroExchangeRates.SeriesId("USD"));
    }

    // The rouble (suspended 2022), the lev (Bulgaria joined the euro) and the indicative peso keep their history
    // but never read as current; the 29 rates the ECB still sets do.
    [Fact]
    public async Task Import_MarksTheRatesTheEcbNoLongerSets()
    {
        await _sut.Import(CancellationToken.None);

        var series = await _dbContext.Set<FredSeries>().ToListAsync(CancellationToken.None);
        series.Count(s => !s.Discontinued).Should().Be(29);
        series
            .Where(s => s.Discontinued)
            .Select(s => EuroExchangeRates.CurrencyOf(s.SeriesId))
            .Should()
            .Contain(["RUB", "BGN", "ARS", "HRK"])
            .And.NotContain(["PLN", "ISK", "USD"]);
    }

    [Fact]
    public async Task Import_ReadsAHistoryOnce_ThenOnlyTheWindow()
    {
        var cancellationToken = CancellationToken.None;

        await _sut.Import(cancellationToken);
        var firstRun = _requested.ToList();
        _requested.Clear();
        await _sut.Import(cancellationToken);

        var zloty = await _seriesRepo.GetBySeriesId(Zloty).SingleAsync(cancellationToken);
        var observations = await _observationRepo
            .GetBySeries(zloty)
            .OrderBy(o => o.Date)
            .ToListAsync(cancellationToken);
        observations.Should().HaveCount(20);
        observations.Single(o => o.Date == new DateOnly(1999, 12, 31)).Value.Should().BeNull();
        observations[^1].Value.Should().Be(4.449m);
        zloty.ObservationStart.Should().Be(new DateOnly(1999, 12, 27));
        zloty.ObservationEnd.Should().Be(new DateOnly(2026, 12, 4));
        firstRun
            .Should()
            .ContainSingle(uri =>
                uri.Query.Contains("startPeriod=1999-12-07", StringComparison.Ordinal)
            );
        _requested
            .Should()
            .NotContain(uri =>
                uri.AbsolutePath.EndsWith("/D.PLN.EUR.SP00.A", StringComparison.Ordinal)
            )
            .And.ContainSingle(uri =>
                uri.Query.Contains("startPeriod=2026-11-03", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task Import_RewritesARateTheEcbCorrected()
    {
        var cancellationToken = CancellationToken.None;
        await _sut.Import(cancellationToken);
        var zloty = await _seriesRepo.GetBySeriesId(Zloty).SingleAsync(cancellationToken);
        var lastDay = await _observationRepo
            .GetBySeries(zloty)
            .SingleAsync(o => o.Date == new DateOnly(2026, 12, 4), cancellationToken);
        lastDay.Value = 4.5m;
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _sut.Import(cancellationToken);

        lastDay.Value.Should().Be(4.449m);
    }

    [Fact]
    public async Task Import_ARateTheEcbNoLongerListsKeepsItsHistory()
    {
        var cancellationToken = CancellationToken.None;
        var retired = new FredSeries
        {
            SeriesId = "ECB-EXR.D.XEU.EUR.SP00.A",
            Title = "European currency unit per euro",
            Source = IndicatorSource.Ecb,
            SourceKey = "EXR.D.XEU.EUR.SP00.A",
            CountryCode = "EZ",
            ObservationEnd = new DateOnly(1998, 12, 31),
        };
        _dbContext.Set<FredSeries>().Add(retired);
        _dbContext
            .Set<FredObservation>()
            .Add(
                new FredObservation
                {
                    FredSeriesId = retired.Id,
                    Date = new DateOnly(1998, 12, 31),
                    Value = 1m,
                }
            );
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _sut.Import(cancellationToken);

        retired.Discontinued.Should().BeTrue();
        (await _observationRepo.GetBySeries(retired).CountAsync(cancellationToken)).Should().Be(1);
    }

    // The rouble's stored history stops a month before the last rate the ECB lists for it, and the window reads only
    // the rates still set, so the rouble's last days are read on their own; the lev's history is complete.
    [Fact]
    public async Task Import_CatchesUpTheLastDaysOfARateTheEcbStoppedSetting()
    {
        var cancellationToken = CancellationToken.None;
        _dbContext
            .Set<FredSeries>()
            .AddRange(
                StoredRate("RUB", new DateOnly(2022, 2, 1)),
                StoredRate("BGN", new DateOnly(2025, 12, 31))
            );
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _sut.Import(cancellationToken);

        _requested
            .Should()
            .ContainSingle(uri =>
                uri.AbsolutePath.EndsWith("/D.RUB.EUR.SP00.A", StringComparison.Ordinal)
            )
            .Which.Query.Should()
            .Contain("startPeriod=2022-01-01");
        _requested
            .Should()
            .NotContain(uri =>
                uri.AbsolutePath.EndsWith("/D.BGN.EUR.SP00.A", StringComparison.Ordinal)
            );
    }

    // 1999-12-31 was a TARGET holiday: a rate stored for it is cleared when the ECB states the day without one.
    [Fact]
    public async Task Import_ClearsARateStoredForADayTheEcbSetNone()
    {
        var cancellationToken = CancellationToken.None;
        var zloty = StoredRate("PLN", new DateOnly(2000, 1, 7));
        zloty.Discontinued = false;
        _dbContext.Set<FredSeries>().Add(zloty);
        var holiday = new FredObservation
        {
            FredSeriesId = zloty.Id,
            Date = new DateOnly(1999, 12, 31),
            Value = 4.17m,
        };
        _dbContext.Set<FredObservation>().Add(holiday);
        await _dbContext.SaveChangesAsync(cancellationToken);
        _window = Fixture("ecb-exr-pln-1999-12.json");

        await _sut.Import(cancellationToken);

        holiday.Value.Should().BeNull();
        (await _observationRepo.GetBySeries(zloty).CountAsync(cancellationToken)).Should().Be(10);
        zloty.ObservationEnd.Should().Be(new DateOnly(2000, 1, 7));
    }

    // The lev stopped on 2025-12-31, within the window the zloty still needs; the ECB then states that last day without
    // a rate, so the stored one is cleared and the lev's last day becomes the day before.
    [Fact]
    public async Task Import_ARateStoppedWithinTheWindowTakesAWithdrawalOfItsLastDay()
    {
        var cancellationToken = CancellationToken.None;
        var zloty = StoredRate("PLN", new DateOnly(2026, 1, 9));
        zloty.Discontinued = false;
        var lev = StoredRate("BGN", new DateOnly(2025, 12, 31));
        lev.ObservationStart = new DateOnly(2025, 12, 30);
        _dbContext.Set<FredSeries>().AddRange(zloty, lev);
        _dbContext
            .Set<FredObservation>()
            .AddRange(
                new FredObservation
                {
                    FredSeriesId = lev.Id,
                    Date = new DateOnly(2025, 12, 30),
                    Value = 1.9558m,
                },
                new FredObservation
                {
                    FredSeriesId = lev.Id,
                    Date = new DateOnly(2025, 12, 31),
                    Value = 1.9558m,
                }
            );
        await _dbContext.SaveChangesAsync(cancellationToken);
        _window = """
            {"dataSets":[{"series":{"0:0:0:0:0":{"observations":{"0":[1.9558],"1":[null]}}}}],
             "structure":{"dimensions":{
               "series":[{"id":"FREQ","values":[{"id":"D"}]},{"id":"CURRENCY","values":[{"id":"BGN"}]},
                 {"id":"CURRENCY_DENOM","values":[{"id":"EUR"}]},{"id":"EXR_TYPE","values":[{"id":"SP00"}]},
                 {"id":"EXR_SUFFIX","values":[{"id":"A"}]}],
               "observation":[{"id":"TIME_PERIOD","values":[{"id":"2025-12-30"},{"id":"2025-12-31"}]}]}}}
            """;

        await _sut.Import(cancellationToken);

        var lastDay = await _observationRepo
            .GetBySeries(lev)
            .SingleAsync(o => o.Date == new DateOnly(2025, 12, 31), cancellationToken);
        lastDay.Value.Should().BeNull();
        lev.ObservationEnd.Should().Be(new DateOnly(2025, 12, 30));
        _requested
            .Should()
            .NotContain(uri =>
                uri.AbsolutePath.EndsWith("/D.BGN.EUR.SP00.A", StringComparison.Ordinal)
            );
    }

    // The ECB lists the lev's newest day, 2025-12-31, without a rate, and the stored lev ends on 2025-12-29. The lev's
    // days after it are read once: 2025-12-30 holds a rate, 2025-12-31 is stored without one, and nothing is left to
    // read the next cycle.
    [Fact]
    public async Task Import_ReadsTheDaysAfterAStoppedRatesLastStoredDayOnce()
    {
        var cancellationToken = CancellationToken.None;
        var lev = StoredRate("BGN", new DateOnly(2025, 12, 29));
        _dbContext.Set<FredSeries>().Add(lev);
        _dbContext
            .Set<FredObservation>()
            .Add(
                new FredObservation
                {
                    FredSeriesId = lev.Id,
                    Date = new DateOnly(2025, 12, 29),
                    Value = 1.9558m,
                }
            );
        await _dbContext.SaveChangesAsync(cancellationToken);
        _list = """
            {"dataSets":[{"series":{
               "0:0:0:0:0":{"attributes":[0,0],"observations":{"1":[4.449]}},
               "0:1:0:0:0":{"attributes":[1,0],"observations":{"0":[null]}}}}],
             "structure":{
               "dimensions":{
                 "series":[{"id":"FREQ","values":[{"id":"D","name":"Daily"}]},
                   {"id":"CURRENCY","values":[{"id":"PLN","name":"Polish zloty"},{"id":"BGN","name":"Bulgarian lev"}]},
                   {"id":"CURRENCY_DENOM","values":[{"id":"EUR","name":"Euro"}]},
                   {"id":"EXR_TYPE","values":[{"id":"SP00","name":"Spot"}]},
                   {"id":"EXR_SUFFIX","values":[{"id":"A","name":"Average"}]}],
                 "observation":[{"id":"TIME_PERIOD","values":[{"id":"2025-12-31"},{"id":"2026-12-04"}]}]},
               "attributes":{"series":[
                 {"id":"UNIT","values":[{"id":"PLN","name":"Polish zloty"},{"id":"BGN","name":"Bulgarian lev"}]},
                 {"id":"UNIT_MULT","values":[{"id":"0"}]}]}}}
            """;
        _lev = """
            {"dataSets":[{"series":{"0:0:0:0:0":{"observations":{"0":[1.9558],"1":[1.9558],"2":[null]}}}}],
             "structure":{"dimensions":{
               "series":[{"id":"FREQ","values":[{"id":"D"}]},{"id":"CURRENCY","values":[{"id":"BGN"}]},
                 {"id":"CURRENCY_DENOM","values":[{"id":"EUR"}]},{"id":"EXR_TYPE","values":[{"id":"SP00"}]},
                 {"id":"EXR_SUFFIX","values":[{"id":"A"}]}],
               "observation":[{"id":"TIME_PERIOD","values":[{"id":"2025-12-29"},{"id":"2025-12-30"},{"id":"2025-12-31"}]}]}}}
            """;

        await _sut.Import(cancellationToken);
        var firstRun = _requested.ToList();
        _requested.Clear();
        await _sut.Import(cancellationToken);

        lev.Discontinued.Should().BeTrue();
        lev.ObservationEnd.Should().Be(new DateOnly(2025, 12, 30));
        (
            await _observationRepo
                .GetBySeries(lev)
                .SingleAsync(o => o.Date == new DateOnly(2025, 12, 31), cancellationToken)
        )
            .Value.Should()
            .BeNull();
        firstRun
            .Should()
            .ContainSingle(uri =>
                uri.AbsolutePath.EndsWith("/D.BGN.EUR.SP00.A", StringComparison.Ordinal)
            )
            .Which.Query.Should()
            .Contain("startPeriod=2025-11-28");
        _requested
            .Should()
            .NotContain(uri =>
                uri.AbsolutePath.EndsWith("/D.BGN.EUR.SP00.A", StringComparison.Ordinal)
            );
    }

    // The lev's last stored day, 2025-12-31, was stated without a rate and its last rate is 2025-12-29; the ECB then
    // states a rate for 2025-12-31 inside the window the zloty still needs, so the lev takes it.
    [Fact]
    public async Task Import_AStoppedRateTakesARateForADayStoredWithoutOne()
    {
        var cancellationToken = CancellationToken.None;
        var zloty = StoredRate("PLN", new DateOnly(2026, 1, 30));
        zloty.Discontinued = false;
        var lev = StoredRate("BGN", new DateOnly(2025, 12, 29));
        lev.ObservationStart = new DateOnly(2025, 12, 29);
        _dbContext.Set<FredSeries>().AddRange(zloty, lev);
        var lastDay = new FredObservation
        {
            FredSeriesId = lev.Id,
            Date = new DateOnly(2025, 12, 31),
        };
        _dbContext
            .Set<FredObservation>()
            .AddRange(
                new FredObservation
                {
                    FredSeriesId = lev.Id,
                    Date = new DateOnly(2025, 12, 29),
                    Value = 1.9558m,
                },
                lastDay
            );
        await _dbContext.SaveChangesAsync(cancellationToken);
        _window = """
            {"dataSets":[{"series":{"0:0:0:0:0":{"observations":{"0":[1.9558]}}}}],
             "structure":{"dimensions":{
               "series":[{"id":"FREQ","values":[{"id":"D"}]},{"id":"CURRENCY","values":[{"id":"BGN"}]},
                 {"id":"CURRENCY_DENOM","values":[{"id":"EUR"}]},{"id":"EXR_TYPE","values":[{"id":"SP00"}]},
                 {"id":"EXR_SUFFIX","values":[{"id":"A"}]}],
               "observation":[{"id":"TIME_PERIOD","values":[{"id":"2025-12-31"}]}]}}}
            """;

        await _sut.Import(cancellationToken);

        lastDay.Value.Should().Be(1.9558m);
        lev.ObservationEnd.Should().Be(new DateOnly(2025, 12, 31));
        _requested
            .Should()
            .ContainSingle(uri =>
                uri.Query.Contains("startPeriod=2025-12-30", StringComparison.Ordinal)
            )
            .Which.AbsolutePath.Should()
            .EndWith("/D..EUR.SP00.A");
    }

    private static FredSeries StoredRate(string currency, DateOnly observationEnd) =>
        new()
        {
            SeriesId = EuroExchangeRates.SeriesId(currency),
            Title = $"{currency} per euro",
            Source = IndicatorSource.Ecb,
            SourceKey = $"EXR.D.{currency}.EUR.SP00.A",
            CountryCode = "EZ",
            Discontinued = true,
            ObservationEnd = observationEnd,
        };

    // A list read that is not the ECB's answer fails the cycle and stores nothing, so the worker retries it.
    [Fact]
    public async Task Import_ARefusedListStoresNothing()
    {
        _list = "<html>Service unavailable</html>";

        var import = () => _sut.Import(CancellationToken.None);

        await import.Should().ThrowAsync<InvalidDataException>();
        (await _dbContext.Set<FredSeries>().CountAsync(CancellationToken.None)).Should().Be(0);
    }

    // Active non-FX ECB series (FM, EST, YC, IRS — including rows whose older monthly ObservationEnd would otherwise
    // drag the FX refresh window back years, and legacy rows without SourceKey) must remain active and untouched when
    // the FX importer refreshes EXR rates.
    [Fact]
    public async Task Import_LeavesNonExchangeRateEcbSeriesActiveAndOutOfTheExchangeRateWindow()
    {
        var cancellationToken = CancellationToken.None;
        var activePln = StoredRate("PLN", new DateOnly(2026, 12, 4));
        activePln.Discontinued = false;
        var legacyFxWithoutSourceKey = new FredSeries
        {
            SeriesId = "ECB-EXR.D.XEU.EUR.SP00.A",
            Title = "European currency unit per euro",
            Source = IndicatorSource.Ecb,
            SourceKey = null,
            CountryCode = "EZ",
            ObservationEnd = new DateOnly(1998, 12, 31),
        };
        var depositFacility = new FredSeries
        {
            SeriesId = "ECB-FM.D.U2.EUR.4F.KR.DFR.LEV",
            Title = "ECB Deposit Facility Rate",
            Category = FredSeriesCategory.InterestRates,
            Source = IndicatorSource.Ecb,
            SourceKey = "FM.D.U2.EUR.4F.KR.DFR.LEV",
            CountryCode = "EZ",
            Frequency = "D",
            Units = "Percent",
            SeasonalAdjustment = "NSA",
            ObservationStart = new DateOnly(2022, 7, 26),
            ObservationEnd = new DateOnly(2022, 7, 28),
            Discontinued = false,
        };
        var germanConvergenceYield = new FredSeries
        {
            SeriesId = "ECB-IRS.M.DE.L.L40.CI.0000.EUR.N.Z",
            Title = "Germany 10-Year Government Bond Yield (Convergence)",
            Category = FredSeriesCategory.InterestRates,
            Source = IndicatorSource.Ecb,
            SourceKey = "IRS.M.DE.L.L40.CI.0000.EUR.N.Z",
            CountryCode = "DE",
            Frequency = "M",
            Units = "Percent",
            SeasonalAdjustment = "NSA",
            ObservationStart = new DateOnly(2020, 1, 1),
            ObservationEnd = new DateOnly(2020, 1, 1),
            Discontinued = false,
        };
        var legacyRateWithoutSourceKey = new FredSeries
        {
            SeriesId = "ECB-EST.B.EU000A2X2A25.WT",
            Title = "Euro Short-Term Rate (€STR)",
            Category = FredSeriesCategory.InterestRates,
            Source = IndicatorSource.Ecb,
            SourceKey = null,
            CountryCode = "EZ",
            Frequency = "D",
            Units = "Percent",
            ObservationEnd = new DateOnly(2021, 1, 4),
            Discontinued = false,
        };
        _dbContext
            .Set<FredSeries>()
            .AddRange(
                activePln,
                legacyFxWithoutSourceKey,
                depositFacility,
                germanConvergenceYield,
                legacyRateWithoutSourceKey
            );
        _dbContext
            .Set<FredObservation>()
            .AddRange(
                new FredObservation
                {
                    FredSeriesId = depositFacility.Id,
                    Date = new DateOnly(2022, 7, 28),
                    Value = 0m,
                },
                new FredObservation
                {
                    FredSeriesId = germanConvergenceYield.Id,
                    Date = new DateOnly(2020, 1, 1),
                    Value = -0.25m,
                }
            );
        await _dbContext.SaveChangesAsync(cancellationToken);

        await _sut.Import(cancellationToken);

        depositFacility.Discontinued.Should().BeFalse();
        depositFacility.Category.Should().Be(FredSeriesCategory.InterestRates);
        depositFacility.Units.Should().Be("Percent");
        germanConvergenceYield.Discontinued.Should().BeFalse();
        germanConvergenceYield.CountryCode.Should().Be("DE");
        germanConvergenceYield.Frequency.Should().Be("M");
        legacyRateWithoutSourceKey.Discontinued.Should().BeFalse();
        legacyFxWithoutSourceKey.Discontinued.Should().BeTrue();
        (await _observationRepo.GetBySeries(germanConvergenceYield).SingleAsync(cancellationToken))
            .Value.Should()
            .Be(-0.25m);

        // The FX window start comes from PLN (2026-12-04 - 31 days = 2026-11-03), never from the 2020 IRS series.
        _requested
            .Should()
            .ContainSingle(uri =>
                uri.AbsolutePath.EndsWith("/D..EUR.SP00.A", StringComparison.Ordinal)
                && uri.Query.Contains("startPeriod=", StringComparison.Ordinal)
            )
            .Which.Query.Should()
            .Contain("startPeriod=2026-11-03");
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
                    Content = new StringContent(body(request.RequestUri!)),
                }
            );
    }
}
