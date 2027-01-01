using System.Globalization;
using Equibles.Fred.HostedService;
using Equibles.Fred.HostedService.Canada;
using Equibles.Fred.HostedService.Services;

namespace Equibles.UnitTests.Fred;

// The Bank of Canada's Valet and Statistics Canada's WDS answers as they were served on 2026-11-02.
public class CanadianIndicatorSourcesTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", name));

    [Fact]
    public void ValetObservationsAreReadAsStated_WhateverTheMachineCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var points = CanadianIndicatorSources.ParseValet(
                Fixture("valet-v39079-2026-09.json"),
                "V39079"
            );

            points.Should().HaveCount(44);
            points[0].Should().Be(new IndicatorPoint(new DateOnly(2026, 9, 1), 2.25m));
            points[^1].Should().Be(new IndicatorPoint(new DateOnly(2026, 10, 30), 2.50m));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void AValetAnswerForAnotherSeriesIsRefused()
    {
        var read = () =>
            CanadianIndicatorSources.ParseValet(Fixture("valet-v39079-2026-09.json"), "AVG.INTWO");

        read.Should().Throw<InvalidDataException>();
    }

    // One answer can carry several vectors; each series reads only its own.
    [Fact]
    public void StatisticsCanadaPointsAreReadForTheVectorAskedFor()
    {
        var json = Fixture("statcan-cpi-2026.json");

        var cpi = CanadianIndicatorSources.ParseStatCan(json, "41690973");
        var trim = CanadianIndicatorSources.ParseStatCan(json, "108785715");

        cpi.Should().HaveCount(9);
        cpi[^1].Should().Be(new IndicatorPoint(new DateOnly(2026, 9, 1), 170.0m));
        trim[^1].Should().Be(new IndicatorPoint(new DateOnly(2026, 9, 1), 1.8m));
        var other = () => CanadianIndicatorSources.ParseStatCan(json, "2062815");
        other.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void AddressesNameTheSeriesAndTheWindow()
    {
        CanadianIndicatorSources
            .ValetAddress("BD.CDN.10YR.DQ.YLD", new DateOnly(2026, 1, 2))
            .ToString()
            .Should()
            .Be(
                "https://www.bankofcanada.ca/valet/observations/BD.CDN.10YR.DQ.YLD/json?start_date=2026-01-02"
            );
        CanadianIndicatorSources
            .StatCanAddress("41690973", new DateOnly(2026, 1, 1), new DateOnly(2026, 11, 2))
            .AbsoluteUri.Should()
            .Contain(
                "vectorIds=%2241690973%22&startRefPeriod=2026-01-01&endReferencePeriod=2026-11-02"
            );
    }

    // The figure each release's own announcement led with, in the series' stated units: 74.4 billion dollars of retail
    // sales in October 2026, a 4.5 billion trade surplus, an industrial price index down 2.9% to 146.2, and so on.
    [Theory]
    [InlineData("STATCAN-V1446859483", "Retail trade", "2026-10-01", 74381019)]
    [InlineData(
        "STATCAN-V87008984",
        "Canadian international merchandise trade",
        "2026-10-01",
        4544.6
    )]
    [InlineData("STATCAN-V1675119645", "Building permits", "2026-10-01", 13607077)]
    [InlineData("STATCAN-V800450", "Monthly Survey of Manufacturing", "2026-10-01", 82296776)]
    [InlineData("STATCAN-V1545665354", "Wholesale trade", "2026-10-01", 91715932)]
    [InlineData(
        "STATCAN-V1230995983",
        "Industrial product and raw materials price indexes",
        "2026-11-01",
        146.2
    )]
    [InlineData(
        "STATCAN-V79310773",
        "Payroll employment, earnings and hours, and job vacancies",
        "2026-10-01",
        18438777
    )]
    [InlineData(
        "STATCAN-V1705315926",
        "Investment in building construction",
        "2026-10-01",
        22996769235
    )]
    [InlineData(
        "STATCAN-V61915649",
        "Canada's international transactions in securities",
        "2026-10-01",
        28798
    )]
    [InlineData(
        "STATCAN-V1409153",
        "Labour productivity, hourly compensation and unit labour cost",
        "2026-07-01",
        105.59
    )]
    [InlineData(
        "STATCAN-V61915304",
        "Canada's balance of international payments",
        "2026-07-01",
        4482
    )]
    [InlineData(
        "STATCAN-V61916596",
        "Canada's international investment position",
        "2026-07-01",
        2068611
    )]
    public void EachLinkedReleaseReadsTheFigureItAnnounced(
        string seriesId,
        string release,
        string period,
        double announced
    )
    {
        var series = CuratedSeriesRegistry.Series.Single(s => s.SeriesId == seriesId);

        var points = CanadianIndicatorSources.ParseStatCan(
            Fixture("statcan-releases-2027-01-01.json"),
            series.SourceKey
        );

        points[^1]
            .Should()
            .Be(
                new IndicatorPoint(
                    DateOnly.Parse(period, CultureInfo.InvariantCulture),
                    (decimal)announced
                )
            );
        CanadianReleaseCalendarSources.ReleaseOfSeries[seriesId].Should().Be(release);
    }
}
