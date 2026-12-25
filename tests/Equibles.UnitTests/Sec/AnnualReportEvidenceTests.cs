using System.Globalization;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.UnitTests.Sec;

// Every report below is as filed: accession, filing date, and the full years or figures it states.
public class AnnualReportEvidenceTests
{
    private static DateOnly Day(string value) =>
        DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static AnnualReportFigure Figure(
        string accession,
        string filed,
        string tag,
        string start,
        string end,
        decimal value
    ) => new(tag, "USD", Day(start), Day(end), value, accession, Day(filed));

    private static IEnumerable<AnnualReportFigure> Report(
        string accession,
        string filed,
        params string[] years
    ) =>
        years.Select(year =>
            Figure(accession, filed, "WeightedAverageShares", year[..10], year[11..], 1m)
        );

    // Implant Sciences, June years.
    private static readonly AnnualReportFigure[] JuneFiler =
    [
        .. Report(
            "0001068874-14-000046",
            "2014-09-29",
            "2012-07-01/2013-06-30",
            "2013-07-01/2014-06-30"
        ),
        .. Report(
            "0001068874-15-000060",
            "2015-10-05",
            "2013-07-01/2014-06-30",
            "2014-07-01/2015-06-30"
        ),
        .. Report(
            "0001068874-16-000114",
            "2016-10-14",
            "2014-07-01/2015-06-30",
            "2015-07-01/2016-06-30"
        ),
    ];

    // Destination Maternity moved from September to the Saturday nearest 31 January in 2015.
    private static readonly AnnualReportFigure[] ChangedYearEnd =
    [
        .. Report(
            "0001564590-13-001431",
            "2013-12-13",
            "2011-10-01/2012-09-30",
            "2012-10-01/2013-09-30"
        ),
        .. Report(
            "0001564590-14-006193",
            "2014-12-12",
            "2012-10-01/2013-09-30",
            "2013-10-01/2014-09-30"
        ),
        .. Report(
            "0001564590-16-016192",
            "2016-04-14",
            "2013-10-01/2014-09-30",
            "2015-02-01/2016-01-30"
        ),
        .. Report(
            "0001564590-17-006478",
            "2017-04-13",
            "2015-02-01/2016-01-30",
            "2016-01-31/2017-01-28"
        ),
        .. Report(
            "0001564590-18-008458",
            "2018-04-19",
            "2016-01-31/2017-01-28",
            "2017-01-29/2018-02-03"
        ),
    ];

    private static HistoricalFiscalCalendar CalendarOf(params AnnualReportFigure[] figures)
    {
        var evidence = new AnnualReportEvidence(figures);
        var yearEnd = evidence.YearEnd();
        return new HistoricalFiscalCalendar(
            [],
            [],
            yearEnd?.Month,
            yearEnd?.Day,
            eras: evidence.Eras(),
            yearEndFromReports: yearEnd != null
        );
    }

    [Fact]
    public void YearEnd_ReportsThatAgree_IsTheirs()
    {
        new AnnualReportEvidence(JuneFiler).YearEnd().Should().Be((6, 30));
        new AnnualReportEvidence(JuneFiler).Eras().Should().BeEmpty();
    }

    // The comparative of a single report ends on the same day a year earlier, which is no second report.
    [Fact]
    public void YearEnd_OneReport_IsNotGuessed()
    {
        var evidence = new AnnualReportEvidence([.. JuneFiler.Take(2)]);

        evidence.YearEnd().Should().BeNull();
        evidence.Eras().Should().BeEmpty();
    }

    // A 52/53-week year ends up to a few days into the next month, and is recorded on the month it closes.
    [Fact]
    public void YearEnd_WeekYearClosingInFebruary_IsJanuary()
    {
        new AnnualReportEvidence([.. ChangedYearEnd.Skip(5)]).YearEnd().Should().Be((1, 31));
    }

    // A 10-K can tag a schedule for a year that has not ended; the report's own year is the one before.
    [Fact]
    public void YearEnd_SpanEndingAfterTheFiling_IsNoEvidence()
    {
        AnnualReportFigure[] figures =
        [
            .. JuneFiler,
            .. Report("0001068874-16-000114", "2016-10-14", "2016-01-01/2016-12-31"),
        ];

        new AnnualReportEvidence(figures).YearEnd().Should().Be((6, 30));
    }

    [Fact]
    public void Resolve_TrailingTwelveMonthsInAQuarterlyReport_IsNoFiscalYear()
    {
        // Implant Sciences' 10-Q of December 2016 states October 2014 to September 2015.
        CalendarOf(JuneFiler).Resolve(Day("2014-10-01"), Day("2015-09-30")).Should().BeNull();
    }

    [Fact]
    public void Eras_ChangedYearEnd_PlaceEachYearOnItsOwnCalendar()
    {
        new AnnualReportEvidence(ChangedYearEnd).YearEnd().Should().BeNull();
        var calendar = CalendarOf(ChangedYearEnd);

        calendar
            .Resolve(Day("2012-10-01"), Day("2013-09-30"))
            .Should()
            .Be((2013, SecFiscalPeriod.FullYear));
        calendar
            .Resolve(Day("2014-09-30"), Day("2014-09-30"))
            .Should()
            .Be((2014, SecFiscalPeriod.FullYear));
        calendar
            .Resolve(Day("2015-02-01"), Day("2016-01-30"))
            .Should()
            .Be((2016, SecFiscalPeriod.FullYear));
        calendar
            .Resolve(Day("2017-01-29"), Day("2018-02-03"))
            .Should()
            .Be((2018, SecFiscalPeriod.FullYear));
        // A quarter keeps its filing's label, as do the months between the two calendars.
        calendar.Resolve(Day("2013-10-01"), Day("2013-12-31")).Should().BeNull();
        calendar.Resolve(Day("2014-10-01"), Day("2014-12-31")).Should().BeNull();
        calendar.RefusesCalendar(Day("2014-10-01"), Day("2014-12-31")).Should().BeFalse();
    }

    // Luokung closed September 2017 and, after a merger, December 2017: fiscal 2017 cannot hold both.
    [Fact]
    public void Eras_TwoYearsEndingInOneCalendarYear_LeaveBothCalendarsOut()
    {
        AnnualReportFigure[] figures =
        [
            .. Report(
                "0001213900-17-000455",
                "2017-01-18",
                "2014-10-01/2015-09-30",
                "2015-10-01/2016-09-30"
            ),
            .. Report(
                "0001213900-18-001486",
                "2018-02-09",
                "2015-10-01/2016-09-30",
                "2016-10-01/2017-09-30"
            ),
            .. Report(
                "0001213900-18-013839",
                "2018-10-12",
                "2016-01-01/2016-12-31",
                "2017-01-01/2017-12-31"
            ),
            .. Report(
                "0001213900-19-007032",
                "2019-04-24",
                "2017-01-01/2017-12-31",
                "2018-01-01/2018-12-31"
            ),
        ];

        new AnnualReportEvidence(figures).Eras().Should().BeEmpty();
    }

    // WMIH reported total assets of $614 million for 2017; after the Nationstar merger the same
    // registrant's 10-K for 2019 states Nationstar's $18,036 million for that year.
    [Fact]
    public void StatesAnotherCompany_MergedBusinessRestatesTheShellsYear_LeavesTheCompanyOut()
    {
        AnnualReportFigure[] shell =
        [
            Figure(
                "0001564590-18-004269",
                "2018-03-02",
                "NetIncomeLoss",
                "2016-01-01",
                "2016-12-31",
                201_700_000m
            ),
            Figure(
                "0001564590-17-004292",
                "2017-03-14",
                "NetIncomeLoss",
                "2016-01-01",
                "2016-12-31",
                201_700_000m
            ),
            Figure(
                "0001564590-18-004269",
                "2018-03-02",
                "NetIncomeLoss",
                "2017-01-01",
                "2017-12-31",
                25_882_000m
            ),
            Figure(
                "0001564590-18-004269",
                "2018-03-02",
                "Assets",
                "2017-12-31",
                "2017-12-31",
                614_121_000m
            ),
        ];
        var merged = new AnnualReportEvidence([
            .. shell,
            Figure(
                "0000933136-20-000005",
                "2020-02-28",
                "Assets",
                "2017-12-31",
                "2017-12-31",
                18_036_000_000m
            ),
        ]);

        new AnnualReportEvidence(shell).YearEnd().Should().Be((12, 31));
        merged.StatesAnotherCompany().Should().BeTrue();
        merged.YearEnd().Should().BeNull();
        merged.Eras().Should().BeEmpty();
    }

    // Shapeways merged into Galileo's listed shell, and an amended 10-K gives the shell's last year
    // as Shapeways' own.
    [Fact]
    public void StatesAnotherCompany_OnlyAnAmendmentSaysSo_LeavesTheCompanyOut()
    {
        AnnualReportFigure[] original =
        [
            Figure(
                "0001104659-21-041560",
                "2021-03-25",
                "Assets",
                "2020-12-31",
                "2020-12-31",
                139_848_631m
            ),
        ];
        var amended = Figure(
            "0001193125-22-093855",
            "2022-04-01",
            "Assets",
            "2020-12-31",
            "2020-12-31",
            16_742_000m
        ) with
        {
            IsAmendment = true,
        };

        new AnnualReportEvidence(original).StatesAnotherCompany().Should().BeFalse();
        new AnnualReportEvidence([.. original, amended]).StatesAnotherCompany().Should().BeTrue();
    }

    [Fact]
    public void YearEnd_AnAmendment_IsNoSecondReport()
    {
        var figures = JuneFiler
            .Select((figure, index) => figure with { IsAmendment = index > 0 })
            .ToArray();

        new AnnualReportEvidence(figures).YearEnd().Should().BeNull();
    }

    // American DG's 10-K for 2016 restated 2015's operating cash flow to under half after it stopped
    // consolidating a subsidiary; its net income for the year is unchanged, so it is the same company.
    [Fact]
    public void StatesAnotherCompany_RestatedCashFlowAlone_IsTheSameCompany()
    {
        const string cashFlow = "NetCashProvidedByUsedInOperatingActivities";
        var evidence = new AnnualReportEvidence([
            Figure(
                "0001378706-16-000176",
                "2016-03-30",
                cashFlow,
                "2015-01-01",
                "2015-12-31",
                -699_631m
            ),
            Figure(
                "0001378706-16-000176",
                "2016-03-30",
                "NetIncomeLoss",
                "2015-01-01",
                "2015-12-31",
                -5_430_403m
            ),
            Figure(
                "0001378706-17-000008",
                "2017-03-21",
                cashFlow,
                "2015-01-01",
                "2015-12-31",
                -334_445m
            ),
            Figure(
                "0001378706-17-000008",
                "2017-03-21",
                "NetIncomeLoss",
                "2015-01-01",
                "2015-12-31",
                -5_430_403m
            ),
            Figure(
                "0001378706-17-000008",
                "2017-03-21",
                "NetIncomeLoss",
                "2016-01-01",
                "2016-12-31",
                -758_447m
            ),
        ]);

        evidence.StatesAnotherCompany().Should().BeFalse();
        evidence.YearEnd().Should().Be((12, 31));
    }

    // A company with a recorded year end keeps its fingerprint, so nothing of it is read again.
    [Fact]
    public void Fingerprint_WithoutEras_IsUnchanged()
    {
        new HistoricalFiscalCalendar([], [], 6, 30, eras: [])
            .Fingerprint.Should()
            .Be(new HistoricalFiscalCalendar([], [], 6, 30).Fingerprint);
        CalendarOf(ChangedYearEnd)
            .Fingerprint.Should()
            .NotBe(new HistoricalFiscalCalendar([], [], null, null).Fingerprint);
    }
}
