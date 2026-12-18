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
}
