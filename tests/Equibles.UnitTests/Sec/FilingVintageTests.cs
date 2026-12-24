using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A year is decomposed against its inner periods as filed with it, and under a year that restates
/// the one before it those periods stand only where a later filing states them alike. PROG
/// Holdings' fiscal 2025 10-K restates 2024 revenue from 2,463.496M to 2,399.081M; its 2025 quarters
/// were filed at 684.088M, 604.663M and 595.108M and the 2026 10-Qs restate them. NGL Energy
/// Partners' fiscal 2025 10-K restates fiscal 2024 from 6,956.571M to 4,153.307M; its first half was
/// filed at 2,739.934M and restated to 1,515.706M. Values in millions.
/// </summary>
public class FilingVintageTests
{
    private sealed record Version(
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        decimal Value,
        DateOnly FiledDate,
        int SourceRank = 0
    ) : IFiledPeriod;

    private static Version Period(
        string start,
        string end,
        decimal value,
        string filed,
        int rank = 0
    ) => new(DateOnly.Parse(start), DateOnly.Parse(end), value, DateOnly.Parse(filed), rank);

    private static List<Version> Prog(decimal restatedPriorYear = 2_399.081m) =>
        [
            Period("2024-01-01", "2024-12-31", 2_463.496m, "2025-02-19"),
            Period("2024-01-01", "2024-12-31", restatedPriorYear, "2026-02-18"),
            Period("2025-01-01", "2025-12-31", 2_409.223m, "2026-02-18"),
        ];

    private static List<Version> Ngl(decimal restatedPriorYear = 4_153.307m) =>
        [
            Period("2023-04-01", "2024-03-31", 6_956.571m, "2024-06-06"),
            Period("2023-04-01", "2024-03-31", restatedPriorYear, "2025-05-29"),
            Period("2024-04-01", "2025-03-31", 3_469.186m, "2025-05-29"),
            Period("2024-04-01", "2024-09-30", 2_739.934m, "2024-11-12"),
            Period("2024-04-01", "2024-09-30", 1_515.706m, "2025-11-04"),
            Period("2025-04-01", "2025-09-30", 1_296.833m, "2025-11-04"),
        ];

    [Theory]
    [InlineData(2_399.081, true)]
    [InlineData(2_463.496, false)]
    // Within rounding the comparative is the same figure: two tenths of a percent.
    [InlineData(2_460, false)]
    public void RecastsPriorYear_ComparativeDiffersFromTheStandingVersion_IsRecast(
        double restated,
        bool recast
    )
    {
        var versions = Prog((decimal)restated);

        FilingVintage.RecastsPriorYear(versions, versions[^1]).Should().Be(recast);
    }

    [Theory]
    [InlineData(684.088, true)]
    [InlineData(668.428, false)]
    public void StandsAfter_LaterFilingStatesTheQuarterAlike_Stands(double later, bool stands)
    {
        var asFiled = Period("2025-01-01", "2025-03-31", 684.088m, "2025-04-23");
        IFiledPeriod[] versions =
        [
            asFiled,
            Period("2025-01-01", "2025-03-31", (decimal)later, "2026-04-29"),
        ];

        FilingVintage
            .StandsAfter([asFiled], versions, DateOnly.Parse("2026-02-18"))
            .Should()
            .Be(stands);
    }

    [Fact]
    public void StandsAfter_NoLaterFiling_DoesNotStand()
    {
        var asFiled = Period("2025-01-01", "2025-03-31", 684.088m, "2025-04-23");

        FilingVintage
            .StandsAfter([asFiled], [asFiled], DateOnly.Parse("2026-02-18"))
            .Should()
            .BeFalse();
    }

    // Every quarter had a version when the year was filed, so the later restatement is not taken.
    [Fact]
    public void AsFiledWith_EveryPeriodFiledByTheYear_TakesTheVersionsAsFiled()
    {
        List<Version> versions =
        [
            Period("2025-01-01", "2025-03-31", 684.088m, "2025-04-23"),
            Period("2025-01-01", "2025-03-31", 668.428m, "2026-04-29"),
            Period("2025-04-01", "2025-06-30", 604.663m, "2025-07-23"),
        ];

        var (periods, asFiled) = FilingVintage.AsFiledWith(versions, DateOnly.Parse("2026-02-18"));

        asFiled.Should().BeTrue();
        periods.Select(p => p.Value).Should().BeEquivalentTo([684.088m, 604.663m]);
    }

    // A period first filed after the year leaves no full set as filed, so all are the latest.
    [Fact]
    public void AsFiledWith_APeriodFiledAfterTheYear_TakesEveryLatestVersion()
    {
        List<Version> versions =
        [
            Period("2025-01-01", "2025-03-31", 684.088m, "2025-04-23"),
            Period("2025-01-01", "2025-03-31", 668.428m, "2026-04-29"),
            Period("2025-04-01", "2025-06-30", 588.503m, "2026-07-30"),
        ];

        var (periods, asFiled) = FilingVintage.AsFiledWith(versions, DateOnly.Parse("2026-02-18"));

        asFiled.Should().BeFalse();
        periods.Select(p => p.Value).Should().BeEquivalentTo([668.428m, 588.503m]);
    }

    // A periodic report outranks a later release stating the same span.
    [Fact]
    public void Best_PeriodicReportAndLaterRelease_TakesThePeriodicReport()
    {
        List<Version> versions =
        [
            Period("2025-01-01", "2025-03-31", 684.088m, "2025-04-23"),
            Period("2025-01-01", "2025-03-31", 41_799m, "2025-05-01", rank: 2),
        ];

        FilingVintage.Best(versions).Value.Should().Be(684.088m);
    }

    // Two figures filed the same day under one rank resolve to the larger, whatever their order.
    [Fact]
    public void Best_TwoFiguresFiledTheSameDayUnderOneRank_TakesTheSameOneInEitherOrder()
    {
        var smaller = Period("2025-01-01", "2025-03-31", 668.428m, "2025-04-23");
        var larger = Period("2025-01-01", "2025-03-31", 684.088m, "2025-04-23");

        FilingVintage.Best([smaller, larger]).Should().Be(larger);
        FilingVintage.Best([larger, smaller]).Should().Be(larger);
    }

    // A later annual report restating the year itself, beyond rounding, restates it; a version filed
    // after it does not count against it.
    [Theory]
    [InlineData(900, true)]
    [InlineData(1_001, false)]
    public void RestatesItself_EarlierVersionDiffers_IsRestated(double later, bool restated)
    {
        List<Version> versions =
        [
            Period("2024-01-01", "2024-12-31", 1_000m, "2025-03-05"),
            Period("2024-01-01", "2024-12-31", (decimal)later, "2026-03-04"),
        ];

        FilingVintage.RestatesItself(versions, versions[1]).Should().Be(restated);
        FilingVintage.RestatesItself(versions, versions[0]).Should().BeFalse();
    }

    [Fact]
    public void AsFiledCumulative_OnlyALaterVersion_ReturnsNull()
    {
        var versions = Ngl();

        FilingVintage
            .AsFiledCumulative(
                versions,
                DateOnly.Parse("2025-04-01"),
                DateOnly.Parse("2025-09-30"),
                DateOnly.Parse("2025-05-29")
            )
            .Should()
            .BeNull();
        FilingVintage
            .AsFiledCumulative(
                versions,
                DateOnly.Parse("2024-04-01"),
                DateOnly.Parse("2024-09-30"),
                DateOnly.Parse("2025-05-29")
            )!
            .Value.Should()
            .Be(2_739.934m);
    }

    [Theory]
    [InlineData(4_153.307, false)]
    [InlineData(6_956.571, true)]
    public void PerExactPeriod_YearRecastsThePriorYearAndItsHalfYearMovesLater_LeavesTheHalfYearOut(
        double restatedPriorYear,
        bool halfYearStands
    )
    {
        var periods = FilingVintage.PerExactPeriod(Ngl((decimal)restatedPriorYear));

        var halfYear = periods.Where(p => p.PeriodEnd == DateOnly.Parse("2024-09-30")).ToList();
        if (halfYearStands)
            halfYear.Should().ContainSingle().Which.Value.Should().Be(2_739.934m);
        else
            halfYear.Should().BeEmpty();
    }

    // Williams Partners' 2012 10-K moves 2011 revenue from 6,729M to 7,714M and its 2013 10-K repeats it;
    // the quarters of 2011 are stated in the 2011 and 2012 10-Qs only, before the move.
    private static readonly (string End, decimal Value)[] WilliamsQuarters =
    [
        ("2011-03-31", 1_579m),
        ("2011-06-30", 1_671m),
        ("2011-09-30", 1_673m),
    ];

    private static List<Version> Williams(params (string Filed, decimal Value)[] laterYears) =>
        [
            Period("2010-01-01", "2010-12-31", 5_715m, "2011-02-24"),
            Period("2010-01-01", "2010-12-31", 5_715m, "2012-02-28"),
            Period("2010-01-01", "2010-12-31", 6_459m, "2013-02-27"),
            Period("2011-01-01", "2011-12-31", 6_729m, "2012-02-28"),
            .. laterYears.Select(year =>
                Period("2011-01-01", "2011-12-31", year.Value, year.Filed)
            ),
            .. WilliamsQuarterVersions("2011-11-02"),
            .. WilliamsQuarterVersions("2012-10-31"),
        ];

    private static IEnumerable<Version> WilliamsQuarterVersions(string filed) =>
        WilliamsQuarters.Zip(
            ["2011-01-01", "2011-04-01", "2011-07-01"],
            (quarter, start) => Period(start, quarter.End, quarter.Value, filed)
        );

    private static bool Refuses(List<Version> versions, IEnumerable<string> starts)
    {
        var end = versions.Max(version => version.PeriodEnd);
        var year = FilingVintage.Best(
            versions.Where(version =>
                version.PeriodEnd == end && version.PeriodStart == DateOnly.Parse(starts.First())
            )
        );
        var quarters = starts
            .Select(start =>
                FilingVintage.Best(
                    versions.Where(version =>
                        version.PeriodStart == DateOnly.Parse(start)
                        && version.PeriodEnd.DayNumber - version.PeriodStart.DayNumber < 100
                        && version.FiledDate <= year.FiledDate
                    )
                )
            )
            .ToList();
        return FilingVintage.Refuses(year, quarters, versions);
    }

    [Theory]
    [InlineData(-332_848, true)]
    [InlineData(-1_153_244, false)]
    public void PerExactPeriod_InterimFirstStatedAfterTheAnnualReport_CannotReplaceARefusedPeriod(
        int comparative,
        bool withheld
    )
    {
        var adjacent = Period("2023-01-01", "2023-06-20", 7_007m, "2025-10-31");
        List<Version> versions =
        [
            Period("2022-01-01", "2022-12-31", -1_153_244m, "2024-03-05"),
            Period("2022-01-01", "2022-12-31", comparative, "2025-03-26"),
            Period("2023-01-01", "2023-12-31", 1_206_581m, "2025-03-26"),
            adjacent,
        ];

        FilingVintage.PerExactPeriod(versions).Contains(adjacent).Should().Be(!withheld);
    }

    private static readonly string[] QuartersOf2011 = ["2011-01-01", "2011-04-01", "2011-07-01"];

    [Fact]
    public void Refuses_RestatedYearRepeatedByTheNextReport_StillFindsItsQuartersUnproven()
    {
        var versions = Williams(("2013-02-27", 7_714m), ("2014-02-26", 7_714m));

        Refuses(versions, QuartersOf2011).Should().BeTrue();
    }

    // The original figure restored by a third report is dated from that report: what the filings before
    // it repeated proves nothing, what one after it repeats does. The third report is made up.
    [Theory]
    [InlineData(null, true)]
    [InlineData("2014-05-08", false)]
    public void Refuses_YearRestoredToItsFirstFigure_AsksForAStatementSinceTheRestoringReport(
        string quartersRepeated,
        bool refused
    )
    {
        var versions = Williams(("2013-02-27", 7_714m), ("2014-02-26", 6_729m));
        if (quartersRepeated != null)
            versions.AddRange(WilliamsQuarterVersions(quartersRepeated));

        Refuses(versions, QuartersOf2011).Should().Be(refused);
    }

    // The year is first stated beside a restated prior year, then repeated by a report that restates
    // nothing. The repeating report is made up.
    [Fact]
    public void Refuses_YearThatRecastThePriorOneRepeatedByTheNextReport_StillFindsItsQuartersUnproven()
    {
        List<Version> versions =
        [
            .. Prog(),
            Period("2025-01-01", "2025-12-31", 2_409.223m, "2027-02-17"),
            Period("2025-01-01", "2025-03-31", 684.088m, "2025-04-23"),
            Period("2025-04-01", "2025-06-30", 604.663m, "2025-07-23"),
            Period("2025-07-01", "2025-09-30", 595.108m, "2025-10-22"),
        ];

        Refuses(versions, ["2025-01-01", "2025-04-01", "2025-07-01"]).Should().BeTrue();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void Refuses_LaterRecastWithinAnAnnualRun_UsesTheRecastDate(
        bool repeatedAfterRecast,
        bool refused
    )
    {
        // The 2026-02-26 filing recast 2023 cash flow while practically repeating 2024's amount.
        List<Version> versions =
        [
            Period("2023-01-01", "2023-12-31", 92_427_000m, "2024-03-01"),
            Period("2023-01-01", "2023-12-31", 92_427_000m, "2025-03-07"),
            Period("2023-01-01", "2023-12-31", 90_969_000m, "2026-02-26"),
            Period("2024-01-01", "2024-12-31", 61_402_000m, "2025-03-07"),
            Period("2024-01-01", "2024-12-31", 61_409_000m, "2026-02-26"),
            Period("2024-01-01", "2024-09-30", 44_072_000m, "2025-10-30"),
        ];

        var year = versions[4];
        if (repeatedAfterRecast)
        {
            versions.Add(Period("2023-01-01", "2023-12-31", 90_969_000m, "2027-02-23"));
            year = Period("2024-01-01", "2024-12-31", 61_409_000m, "2027-02-23");
            versions.Add(year);
        }
        if (!refused)
            versions.Add(Period("2024-01-01", "2024-09-30", 44_072_000m, "2026-02-26"));

        FilingVintage.Refuses(year, [versions[5]], versions).Should().Be(refused);
    }

    // Williams Companies' 2011 10-K moves 2010 operating income from 44M to 1,407M, leaving out a business
    // spun off after the 10-Qs of 2011 restated the nine months from -398M to -395M: the quarters add up to
    // those nine months and still hold the business, so the year less them (1,802M) is no quarter.
    [Fact]
    public void Refuses_NineMonthsRefiledBeforeTheYearMoved_ProveNothing()
    {
        List<Version> versions =
        [
            Period("2010-01-01", "2010-12-31", 44m, "2011-02-25"),
            Period("2010-01-01", "2010-12-31", 1_407m, "2012-02-28"),
            Period("2010-01-01", "2010-12-31", 1_407m, "2013-02-27"),
            Period("2010-01-01", "2010-09-30", -398m, "2010-10-28"),
            Period("2010-01-01", "2010-09-30", -395m, "2011-11-02"),
            Period("2010-01-01", "2010-03-31", 478m, "2010-05-05"),
            Period("2010-01-01", "2010-03-31", 479m, "2011-05-05"),
            Period("2010-04-01", "2010-06-30", 415m, "2010-08-13"),
            Period("2010-04-01", "2010-06-30", 416m, "2011-08-04"),
            Period("2010-07-01", "2010-09-30", -1_291m, "2010-10-28"),
            Period("2010-07-01", "2010-09-30", -1_290m, "2011-11-02"),
        ];

        Refuses(versions, ["2010-01-01", "2010-04-01", "2010-07-01"]).Should().BeTrue();
    }

    // The restating 10-K states the three quarters alike, then the first one is filed again (all made up).
    // A periodic report that moves it withdraws the proof, whatever a proxy says later; a proxy alone does not.
    [Theory]
    [InlineData(null, 0, null, false)]
    [InlineData("2013-05-09", 0, null, true)]
    [InlineData("2013-05-09", 0, "2013-08-01", true)]
    [InlineData("2013-05-09", 1, null, false)]
    public void Refuses_QuarterMovedSinceTheRestatement_TakesTheBestFilingsWord(
        string moved,
        int movedRank,
        string repeatedByProxy,
        bool refused
    )
    {
        var versions = Williams(("2013-02-27", 7_714m), ("2014-02-26", 7_714m));
        versions.AddRange(WilliamsQuarterVersions("2013-02-27"));
        if (moved != null)
            versions.Add(Period("2011-01-01", "2011-03-31", 1_800m, moved, movedRank));
        if (repeatedByProxy != null)
            versions.Add(Period("2011-01-01", "2011-03-31", 1_579m, repeatedByProxy, rank: 2));
        var year = versions.Last(version => version.Value == 7_714m);
        var asFiledFirst = WilliamsQuarterVersions("2011-11-02").ToList();

        FilingVintage.Refuses(year, asFiledFirst, versions).Should().Be(refused);
    }

    // Two figures one filing date states under one rank resolve to the larger, as everywhere else.
    [Theory]
    [InlineData(1_500, false)]
    [InlineData(1_800, true)]
    public void Refuses_OneDateStatesAQuarterTwice_ReadsTheFigureTheSeriesWould(
        double other,
        bool refused
    )
    {
        var versions = Williams(("2013-02-27", 7_714m));
        versions.AddRange(WilliamsQuarterVersions("2013-02-27"));
        versions.Add(Period("2011-01-01", "2011-03-31", (decimal)other, "2013-02-27"));
        var year = versions.Single(version => version.Value == 7_714m);

        FilingVintage
            .Refuses(year, WilliamsQuarterVersions("2011-11-02").ToList(), versions)
            .Should()
            .Be(refused);
    }

    // NVE's June 2020 10-Q states fiscal 2020 net income at 2.412M beside its 10-Ks' 14.527M: a quarterly
    // report repeating a full year does not move the figure the annual reports state.
    [Fact]
    public void ChangesBasis_LowerRankedFilingStatesAnotherFigureBetween_IsNoRestatement()
    {
        List<Version> versions =
        [
            Period("2019-04-01", "2020-03-31", 14.527m, "2020-05-06"),
            Period("2019-04-01", "2020-03-31", 2.412m, "2020-07-22", rank: 1),
            Period("2019-04-01", "2020-03-31", 14.527m, "2021-05-05"),
        ];

        FilingVintage.ChangesBasis(versions, versions[^1]).Should().BeFalse();
    }
}
