using Equibles.Data;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins the one definition of an ended fund series on PostgreSQL, where its date arithmetic and
/// set operations run: a final portfolio report ends a series, and so does a registrant's report
/// a year or more later that leaves it out, unless the series has reported a later portfolio since.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class EndedFundSeriesTests : IAsyncLifetime
{
    private const string TrustCik = "1742912";
    private const string ClosedSeries = "S000072268";
    private const string SiblingSeries = "S000072269";
    private static readonly DateOnly LastAnnualPeriod = new(2024, 4, 30);
    private static readonly DateOnly DuePeriod = new(2025, 4, 30);

    private readonly ParadeDbFixture _fixture;
    private int _filings;

    public EndedFundSeriesTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Load_SeriesItsRegistrantReportedAYearLaterWithout_HasEndedOnItsLastPortfolioReport()
    {
        await SeedAnnualReport(ClosedSeries, LastAnnualPeriod, "SPAX");
        await SeedAnnualReport(SiblingSeries, DuePeriod, "SIBL");
        await SeedSeries(ClosedSeries, new DateOnly(2025, 1, 31), "SPAX");

        var ended = await Load();

        ended.Should().ContainKey(ClosedSeries).WhoseValue.Should().Be(new DateOnly(2025, 1, 31));
        ended.Should().NotContainKey(SiblingSeries);
    }

    [Fact]
    public async Task Load_LatePortfolioReportDatedTheDuePeriod_StillEndsTheSeries()
    {
        await SeedAnnualReport(ClosedSeries, LastAnnualPeriod, "SPAX");
        await SeedAnnualReport(SiblingSeries, DuePeriod, "SIBL");
        await SeedSeries(ClosedSeries, DuePeriod, "SPAX");

        (await Load()).Should().ContainKey(ClosedSeries).WhoseValue.Should().Be(DuePeriod);
    }

    [Fact]
    public async Task Load_LatePortfolioReportDatedAfterTheDuePeriod_KeepsTheSeriesLive()
    {
        // A fund that reports late and missed its registrant's annual report still trades.
        await SeedAnnualReport(ClosedSeries, LastAnnualPeriod, "SPAX");
        await SeedAnnualReport(SiblingSeries, DuePeriod, "SIBL");
        await SeedSeries(ClosedSeries, DuePeriod.AddMonths(1), "SPAX");

        (await Load()).Should().NotContainKey(ClosedSeries);
    }

    [Fact]
    public async Task Load_RegistrantNotYetReportedAYearLater_EndsNothing()
    {
        await SeedAnnualReport(ClosedSeries, LastAnnualPeriod, "SPAX");
        await SeedAnnualReport(SiblingSeries, DuePeriod.AddDays(-1), "SIBL");

        (await Load()).Should().BeEmpty();
    }

    [Fact]
    public async Task Load_RegistrantReportedAnotherFiscalYearGroupFirst_KeepsTheSeriesLiveUntilItsOwnGroupReports()
    {
        // TBIL's recorded shape: its last annual report covers 2024-08-31, the store lacks its
        // registrant's 2025-08-31 report, and the registrant's next one covers its April group.
        const string tbil = "S000077176";
        await SeedAnnualReport(tbil, new DateOnly(2024, 8, 31), "TBIL");
        await SeedAnnualReport(SiblingSeries, new DateOnly(2026, 4, 30), "SIBL");
        await SeedSeries(tbil, new DateOnly(2026, 3, 31), "TBIL");

        (await Load()).Should().NotContainKey(tbil);

        await SeedAnnualReport("S000077177", new DateOnly(2026, 8, 31), "AUGX");

        (await Load()).Should().ContainKey(tbil).WhoseValue.Should().Be(new DateOnly(2026, 3, 31));
    }

    [Fact]
    public async Task Load_NewestPortfolioReportMarkedFinal_EndsTheSeriesWithoutAnyAnnualReport()
    {
        await SeedSeries("S000076590", new DateOnly(2026, 7, 31), "AGRH", final: true);
        await SeedSeries("S000061337", new DateOnly(2026, 7, 31), "CMDY");

        var ended = await Load();

        ended
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, DateOnly>("S000076590", new DateOnly(2026, 7, 31)));
    }

    [Fact]
    public async Task LoadTickers_EndedSeries_ListsItsClassTickersAndItsNewestAnnualReportsTickers()
    {
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AGIQ",
            Name: "Tidal Trust I",
            Cik: TrustCik
        );
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<Equibles.CommonStocks.Data.Models.EquityIssuer>().Add(trust);
            await seed.SaveChangesAsync();
        }
        var owner = trust.Id;
        await SeedAnnualReport(ClosedSeries, LastAnnualPeriod.AddYears(-1), "OLDX");
        await SeedAnnualReport(ClosedSeries, LastAnnualPeriod, "SPAX");
        await SeedAnnualReport(SiblingSeries, DuePeriod, "SIBL");
        await SeedSeries(ClosedSeries, new DateOnly(2025, 1, 31), "SPAX", issuerId: owner);

        await using var context = _fixture.CreateDbContext();
        var tickers = await EndedFundSeries.LoadTickers(
            context,
            await Load(),
            CancellationToken.None
        );

        tickers
            .Select(row => (row.Ticker, row.EquityIssuerId, row.RegistrantCik))
            .Should()
            .BeEquivalentTo([
                ("SPAX", (Guid?)owner, TrustCik),
                ("SPAX", (Guid?)null, TrustCik),
                ("SPAX-C", (Guid?)null, TrustCik),
            ]);
        tickers.Should().OnlyContain(row => row.LastReport == new DateOnly(2025, 1, 31));
    }

    private async Task<Dictionary<string, DateOnly>> Load()
    {
        await using var context = _fixture.CreateDbContext();
        return await EndedFundSeries.Load(context, CancellationToken.None);
    }

    // One series' row in the trust's N-CEN report for a period: its exchange ticker and a share
    // class stated with the class suffix.
    private async Task SeedAnnualReport(string seriesId, DateOnly period, string ticker)
    {
        var accession = $"0002000000-26-{++_filings:D6}";
        var report = new NCenRegistrantReport
        {
            AccessionNumber = accession,
            RegistrantCik = TrustCik,
            FilingDate = period.AddDays(70),
            ReportEndingPeriod = period,
            DataSetYear = period.Year + 1,
            DataSetQuarter = 1,
        };
        var fund = new NCenFundReport
        {
            FundId = $"{accession}:{seriesId}",
            SeriesId = seriesId,
            RegistrantCik = TrustCik,
            AccessionNumber = accession,
            FilingDate = report.FilingDate,
            ReportEndingPeriod = period,
        };
        fund.ExchangeListings.Add(
            new NCenFundExchangeListing { Exchange = "ARCX", Ticker = ticker }
        );
        fund.ShareClasses.Add(new NCenFundShareClass { ClassId = "C1", Ticker = $"{ticker}-C" });
        report.Funds.Add(fund);
        await using var seed = _fixture.CreateDbContext();
        seed.Set<NCenRegistrantReport>().Add(report);
        await seed.SaveChangesAsync();
    }

    private async Task SeedSeries(
        string seriesId,
        DateOnly latestPeriod,
        string ticker,
        bool final = false,
        Guid? issuerId = null
    )
    {
        var filing = new NportFiling
        {
            RegistrantCik = TrustCik,
            AccessionNumber = $"0003000000-26-{++_filings:D6}",
            FilingDate = latestPeriod.AddDays(55),
            ReportPeriodDate = latestPeriod,
            ReportPeriodEnd = latestPeriod,
            SeriesId = seriesId,
            IsFinalFiling = final,
        };
        var series = new FundSeries
        {
            IdentityKey = $"rc:{TrustCik}:{seriesId}",
            Slug = $"fund-{seriesId.ToLowerInvariant()}",
            EquityIssuerId = issuerId,
            RegistrantCik = TrustCik,
            SeriesId = seriesId,
            SeriesName = "Fund",
            ClassTickers = [ticker],
            LatestNportFilingId = filing.Id,
            LatestReportPeriodDate = latestPeriod,
            LatestFilingDate = filing.FilingDate,
        };
        await using var seed = _fixture.CreateDbContext();
        seed.Set<NportFiling>().Add(filing);
        seed.Set<FundSeries>().Add(series);
        await seed.SaveChangesAsync();
    }
}
