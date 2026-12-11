using Equibles.CommonStocks.Repositories;
using Equibles.Holdings.BusinessLogic.Intelligence.Benchmarks;
using Equibles.Holdings.HostedService.Services.Benchmarks;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Microsoft.Extensions.Options;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// An index tracker's N-PORT holdings weigh the index by issuer. A filer with no CUSIP for a
/// foreign-domiciled US listing states its ISIN alone, and that line weighs the listing too.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class NportSeriesHolderBenchmarkProviderTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly Quarter = new(2026, 6, 30);
    private const string TrackerSeries = "S000004310";
    private const string LinIsin = "IE000S9YS762";

    public NportSeriesHolderBenchmarkProviderTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Load_WeighsIsinOnlyLinesOfAUsListing_NeverAForeignOnlyOrUntrackedCusip()
    {
        var apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple",
            Cik: "0000320193",
            Cusip: "037833100"
        );
        var linde = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LIN",
            Name: "Linde",
            Cik: "0001707925",
            Cusip: "G54950103",
            Isin: LinIsin
        );
        var amcor = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "1AMCR",
            Name: "Amcor",
            Cusip: "G0250X107",
            Isin: "JE00BV7DQ550",
            MarketCountryCode: "IT",
            MarketIdentifierCode: "XMIL"
        );
        DbContext.AddRange(apple, linde, amcor);
        var filing = new NportFiling
        {
            RegistrantCik = "1100663",
            RegistrantName = "iShares Trust",
            AccessionNumber = "nport-tracker-20260630",
            FilingDate = Quarter.AddDays(55),
            SeriesId = TrackerSeries,
            SeriesName = "Core S&P 500 ETF",
            ReportPeriodDate = Quarter,
            ReportPeriodEnd = new DateOnly(2026, 12, 31),
            ParserVersion = NportFiling.CurrentParserVersion,
        };
        filing.Holdings.Add(Line(filing, "037833100", null, 100));
        filing.Holdings.Add(Line(filing, "000000000", LinIsin, 10));
        filing.Holdings.Add(Line(filing, null, LinIsin, 20));
        // Listed only abroad: no US listing binds its ISIN.
        filing.Holdings.Add(Line(filing, "000000000", "JE00BV7DQ550", 30));
        // A real CUSIP we do not track is never rescued by the ISIN beside it.
        filing.Holdings.Add(Line(filing, "123456789", LinIsin, 40));
        filing.ReportedHoldingCount = filing.Holdings.Count;
        DbContext.Add(filing);
        await DbContext.SaveChangesAsync();

        var provider = new NportSeriesHolderBenchmarkProvider(
            DbContext,
            new EquityIssuerRepository(DbContext),
            Options.Create(
                new HolderBenchmarkOptions
                {
                    Trackers =
                    [
                        new HolderBenchmarkTracker
                        {
                            BenchmarkKey = HolderBenchmarkCatalog.Sp500,
                            SeriesId = TrackerSeries,
                        },
                    ],
                }
            ),
            NullLogger<NportSeriesHolderBenchmarkProvider>()
        );

        var benchmark = (await provider.Load(Quarter, default)).Should().ContainSingle().Subject;

        benchmark.Weights.Should().HaveCount(2);
        benchmark.Weights[apple.Id].Should().Be(100);
        benchmark.Weights[linde.Id].Should().Be(10 + 20);
        benchmark.Weights.Should().NotContainKey(amcor.Id);
        benchmark.Coverage.Should().Be(130m / 200m);
    }

    private static NportHolding Line(
        NportFiling filing,
        string cusip,
        string isin,
        decimal valueUsd
    ) =>
        new()
        {
            NportFilingId = filing.Id,
            Name = "Holding",
            Cusip = cusip,
            Isin = isin,
            Balance = valueUsd,
            Units = "NS",
            ValueUsd = valueUsd,
            PercentValue = 1m,
            PayoffProfile = "Long",
            AssetCategory = "EC",
        };
}
