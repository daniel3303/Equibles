using Equibles.Fred.HostedService.UsSchedules;

namespace Equibles.UnitTests.Fred;

// The publishers' own files as served on 2026-12-22. The Federal Reserve's calendar is cut to its
// newest entries, the budget office's index page to its list of schedules and the Committee's page to
// its calendars.
public class UsReleaseSchedulesTests
{
    private static string PathOf(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fred", "Fixtures", $"us-schedule-{name}");

    private static string Fixture(string name) => File.ReadAllText(PathOf(name));

    private static readonly string Bea = Fixture("bea-2026-12-22.json");
    private static readonly string Census = Fixture("census-2026-12-22.html");
    private static readonly string FederalReserve = Fixture("federal-reserve-2026-12-22.json");
    private static readonly string Fomc = Fixture("fomc-2026-12-22.html");
    private static readonly byte[] BudgetOffice2027 = File.ReadAllBytes(
        PathOf("budget-office-2027.pdf")
    );

    private static IReadOnlyDictionary<int, ReleaseScheduleStatement> Agencies() =>
        new[]
        {
            new BeaReleaseSchedule().Parse(Bea),
            new CensusReleaseSchedule().Parse(Census),
            new FederalReserveReleaseSchedule().Parse(FederalReserve),
        }
            .SelectMany(reading => reading.Releases)
            .ToDictionary();

    private static IEnumerable<DateOnly> FirstQuarter(ReleaseScheduleStatement statement) =>
        statement.Dates.Where(date => date.Year == 2027 && date.Month <= 3).Order();

    private static DateOnly[] Days(params string[] days) => days.Select(DateOnly.Parse).ToArray();

    [Fact]
    public void Bea_ReadsGdpAndPersonalIncome()
    {
        var reading = new BeaReleaseSchedule().Parse(Bea);

        reading.Releases.Keys.Should().BeEquivalentTo([53, 54]);
        foreach (var releaseId in new[] { 53, 54 })
            FirstQuarter(reading.Releases[releaseId])
                .Should()
                .Equal(Days("2027-01-28", "2027-02-25", "2027-03-31"));
        reading.Releases[53].Covers(new DateOnly(2027, 12, 31)).Should().BeTrue();
        reading.Releases[53].Covers(new DateOnly(2028, 1, 1)).Should().BeFalse();
        reading.SkippedTitles.Should().Be(32);
    }

    [Theory]
    [InlineData("<!doctype html>")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"Gross Domestic Product":{"release_dates":[]}}""")]
    [InlineData("""{"Gross Domestic Product":{"release_dates":["soon"]}}""")]
    public void Bea_AnotherShape_IsRefused(string body)
    {
        var parse = () => new BeaReleaseSchedule().Parse(body);

        parse.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Census_ReadsItsYear_AndKeepsBothManufacturersReports()
    {
        var reading = new CensusReleaseSchedule().Parse(Census);

        reading.Releases.Keys.Should().BeEquivalentTo([9, 25, 27, 95, 97, 296]);
        FirstQuarter(reading.Releases[9])
            .Should()
            .Equal(Days("2027-01-15", "2027-02-17", "2027-03-16"));
        FirstQuarter(reading.Releases[95])
            .Should()
            .Equal(
                Days(
                    "2027-01-07",
                    "2027-01-27",
                    "2027-02-03",
                    "2027-02-25",
                    "2027-03-04",
                    "2027-03-25"
                )
            );
        reading.Releases[95].Dates.Should().HaveCount(24);
        reading.Releases[296].Dates.Should().HaveCount(4);
        reading.SkippedTitles.Should().Be(10);
    }

    // The page turns to the next year in December, so it must not speak for the month it is read in.
    [Fact]
    public void Census_SpeaksForItsWholeYearOnly()
    {
        var vacancies = new CensusReleaseSchedule().Parse(Census).Releases[296];

        vacancies.Covers(new DateOnly(2026, 12, 31)).Should().BeFalse();
        vacancies.Covers(new DateOnly(2027, 1, 1)).Should().BeTrue();
        vacancies.Covers(new DateOnly(2027, 12, 31)).Should().BeTrue();
    }

    [Theory]
    [InlineData("id=\"calendar\"", "id=\"schedule\"")]
    [InlineData("January 15, 2027", "To be announced")]
    [InlineData("Advance Report on Durable Goods", "Early Report on Durable Goods")]
    public void Census_AnotherShape_IsRefused(string text, string replacement)
    {
        Census.Should().Contain(text);

        var parse = () => new CensusReleaseSchedule().Parse(Census.Replace(text, replacement));

        parse.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void FederalReserve_ReadsDayListsBehindAByteOrderMark()
    {
        var releases = new FederalReserveReleaseSchedule()
            .Parse('\uFEFF' + FederalReserve)
            .Releases;

        releases.Keys.Should().BeEquivalentTo([13, 17, 18, 20, 21]);
        FirstQuarter(releases[13]).Should().Equal(Days("2027-01-15", "2027-02-17", "2027-03-15"));
        // Its January entry carries a trailing space in the title.
        FirstQuarter(releases[18]).Should().Contain(new DateOnly(2027, 1, 29)).And.HaveCount(61);
        releases[20].Dates.Should().Contain(Days("2027-11-04", "2027-11-12", "2027-11-26"));
    }

    // The Board's calendar leaves G.17 out of September 2027 though it is published then.
    [Fact]
    public void FederalReserve_SaysNothingAboutAMonthItLeavesOut()
    {
        var production = new FederalReserveReleaseSchedule().Parse(FederalReserve).Releases[13];

        production.Covers(new DateOnly(2027, 8, 31)).Should().BeTrue();
        production.Covers(new DateOnly(2027, 9, 16)).Should().BeFalse();
        production.Covers(new DateOnly(2027, 10, 1)).Should().BeTrue();
    }

    [Theory]
    [InlineData("<html></html>")]
    [InlineData("""{"events":[]}""")]
    [InlineData(
        """{"events":[{"title":"H.6 - Money Stock Measures","type":"Stat","month":"2027-01","days":"26"}]}"""
    )]
    [InlineData(
        """{"events":[{"title":"H.6 - Money Stock Measures","type":"Stat","month":"2027-02","days":"30"}]}"""
    )]
    [InlineData(
        """{"events":[{"title":"H.6 - Money Stock Measures","type":"Stat","month":"2027-02","days":""}]}"""
    )]
    public void FederalReserve_AnotherShape_IsRefused(string body)
    {
        var parse = () => new FederalReserveReleaseSchedule().Parse(body);

        parse.Should().Throw<InvalidDataException>();
    }

    private static List<DateOnly> Decisions(string page, int year) =>
        new FomcMeetingSchedule()
            .Parse(page)
            .Releases[101]
            .Dates.Where(date => date.Year == year)
            .Order()
            .ToList();

    // Eight meetings are listed for 2027, but the Committee marks October's as a strategy meeting.
    [Fact]
    public void Fomc_ReadsTheLastDayOfEachMeetingThatDecides()
    {
        Decisions(Fomc, 2027)
            .Should()
            .Equal(
                Days(
                    "2027-01-27",
                    "2027-03-17",
                    "2027-04-28",
                    "2027-06-09",
                    "2027-07-28",
                    "2027-09-15",
                    "2027-11-17"
                )
            );
        Decisions(Fomc, 2026).Should().HaveCount(8).And.EndWith(new DateOnly(2026, 12, 9));
        // A meeting that runs into the next month is headed "Apr/May" and "30-1".
        Decisions(Fomc, 2024).Should().HaveCount(8).And.Contain(new DateOnly(2024, 5, 1));
        // The notation vote of August 2025 set no rate.
        Decisions(Fomc, 2025).Should().HaveCount(8).And.NotContain(date => date.Month == 8);
        new FomcMeetingSchedule().Parse(Fomc).SkippedTitles.Should().Be(2);
    }

    [Fact]
    public void Fomc_SpeaksForTheYearsItLists()
    {
        var decisions = new FomcMeetingSchedule().Parse(Fomc).Releases[101];

        decisions.Covers(new DateOnly(2020, 12, 31)).Should().BeFalse();
        decisions.Covers(new DateOnly(2021, 1, 1)).Should().BeTrue();
        decisions.Covers(new DateOnly(2027, 12, 31)).Should().BeTrue();
        decisions.Covers(new DateOnly(2028, 1, 26)).Should().BeFalse();
    }

    [Theory]
    [InlineData("FOMC Meetings</a>", "Meetings</a>")]
    [InlineData(">26-27<", ">To be announced<")]
    [InlineData("fomc-meeting__date", "fomc-meeting__days")]
    [InlineData("fomc-meeting__month", "fomc-meeting__when")]
    [InlineData("Monetary Policy Strategy Meeting", "Cancelled")]
    public void Fomc_AnotherShape_IsRefused(string text, string replacement)
    {
        Fomc.Should().Contain(text);

        var parse = () => new FomcMeetingSchedule().Parse(Fomc.Replace(text, replacement));

        parse.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void BudgetOffice_FindsEachYearsFileOnItsIndexPage()
    {
        var index = Fixture("budget-office-index-2026-12-22.html");

        BudgetOfficeSchedule
            .FindFiles(index, 2026)
            .Select(file => (file.Year, file.Address.AbsoluteUri))
            .Should()
            .Equal(
                (
                    2026,
                    "https://www.whitehouse.gov/wp-content/uploads/2025/09/pfei_schedule_release_dates_cy2026.pdf"
                ),
                (2027, "https://www.whitehouse.gov/wp-content/uploads/2026/10/FY2027-PFEI.pdf")
            );
        BudgetOfficeSchedule.FindFiles(index, 2027).Should().ContainSingle();
        var elsewhere = () =>
            BudgetOfficeSchedule.FindFiles(
                index.Replace("www.whitehouse.gov", "example.com"),
                2027
            );
        elsewhere.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void BudgetOffice_ReadsTheLabourStatisticsRows()
    {
        var releases = BudgetOfficeSchedule.Read(BudgetOffice2027, 2027, Agencies());

        releases.Keys.Should().BeEquivalentTo([10, 13, 46, 50]);
        FirstQuarter(releases[50]).Should().Equal(Days("2027-01-08", "2027-02-05", "2027-03-05"));
        FirstQuarter(releases[10]).Should().Equal(Days("2027-01-13", "2027-02-11", "2027-03-10"));
        FirstQuarter(releases[46]).Should().Equal(Days("2027-01-14", "2027-02-12", "2027-03-12"));
        releases.Values.Should().OnlyContain(statement => statement.Dates.Count == 12);
        // The month the Federal Reserve's own calendar leaves out.
        releases[13].Dates.Should().Contain(new DateOnly(2027, 9, 16));
    }

    // Another year's file has another page size and stray marks recognised as words between its cells.
    [Fact]
    public void BudgetOffice_ReadsAnotherYearsLayout()
    {
        var rows = BudgetOfficeSchedule.ParseRows(
            File.ReadAllBytes(PathOf("budget-office-2026.pdf")),
            2026
        );

        rows.Should().HaveCount(10);
        rows["The Employment Situation"]
            .Take(3)
            .Should()
            .Equal(Days("2026-01-09", "2026-02-06", "2026-03-06"));
        rows["Personal Income and Outlays"][11].Should().Be(new DateOnly(2026, 12, 23));
    }

    [Fact]
    public void BudgetOffice_ARowThatDiffersFromItsAgency_RefusesTheFile()
    {
        var agencies = Agencies().ToDictionary();
        agencies[53] = ReleaseScheduleStatement.Spanning(
            agencies[53]
                .Dates.Select(date =>
                    date == new DateOnly(2027, 6, 25) ? new DateOnly(2027, 6, 24) : date
                )
                .ToList()
        );

        var read = () => BudgetOfficeSchedule.Read(BudgetOffice2027, 2027, agencies);

        read.Should().Throw<InvalidDataException>().WithMessage("*Gross Domestic Product*differs*");
    }

    [Fact]
    public void BudgetOffice_WithoutAnAgencysSchedule_IsRefused()
    {
        var agencies = Agencies().ToDictionary();
        agencies.Remove(9);

        var read = () => BudgetOfficeSchedule.Read(BudgetOffice2027, 2027, agencies);

        read.Should().Throw<InvalidDataException>().WithMessage("*cannot be checked*");
    }

    [Fact]
    public void BudgetOffice_AnotherYearsFileOrNoPdf_IsRefused()
    {
        var anotherYear = () => BudgetOfficeSchedule.ParseRows(BudgetOffice2027, 2028);
        var noPdf = () => BudgetOfficeSchedule.ParseRows("<html></html>"u8.ToArray(), 2027);

        anotherYear.Should().Throw<InvalidDataException>();
        noPdf.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Merge_ALowerPublisherIsHeardOnlyOutsideTheRangesAboveIt()
    {
        var agency = ReleaseScheduleStatement.Spanning(Days("2027-01-15", "2027-02-17"));
        var lower = ReleaseScheduleStatement.Spanning(
            Days("2026-12-16", "2027-01-14", "2027-03-16")
        );

        var merged = ReleaseScheduleMerge.Merge([agency, lower]);

        merged
            .Dates.Order()
            .Should()
            .Equal(Days("2026-12-16", "2027-01-15", "2027-02-17", "2027-03-16"));
        merged.Covers(new DateOnly(2027, 3, 31)).Should().BeTrue();
        merged.Covers(new DateOnly(2027, 4, 1)).Should().BeFalse();
    }
}
