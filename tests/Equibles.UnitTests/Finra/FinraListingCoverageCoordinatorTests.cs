using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;

namespace Equibles.UnitTests.Finra;

public class FinraListingCoverageCoordinatorTests
{
    [Fact]
    public void WholeUniverseKey_StartsWithListingUniversePrefix()
    {
        FinraImportScope.WholeUniverseKey.Should().Be("listings:us");
        FinraImportScope
            .WholeUniverseKey.Should()
            .StartWith(FinraImportScope.ListingUniversePrefix);
    }

    [Fact]
    public void IsFiltered_DistinguishesUnfilteredFromConfiguredSubset()
    {
        FinraImportScope.IsFiltered(null).Should().BeFalse();
        FinraImportScope.IsFiltered([]).Should().BeFalse();
        FinraImportScope.IsFiltered(["", "   "]).Should().BeFalse();
        FinraImportScope.IsFiltered(["AAPL"]).Should().BeTrue();
    }

    [Fact]
    public void OweRange_UnionsBoundsPreservesEarliestOwedSinceAndClearsCoveredConflict()
    {
        var earlier = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var later = new DateTime(2026, 3, 5, 12, 0, 0, DateTimeKind.Utc);
        var row = new FinraListingCoverage
        {
            Dataset = ShortVolumeImportService.Dataset,
            EquityListingId = Guid.NewGuid(),
            SourceTicker = "AAPL",
            OwedFrom = new DateOnly(2026, 2, 10),
            OwedThrough = new DateOnly(2026, 2, 20),
            OwedSince = earlier,
            LastConflictDate = new DateOnly(2026, 2, 5),
        };

        FinraListingCoverageCoordinator.OweRange(
            row,
            new DateOnly(2026, 2, 1),
            new DateOnly(2026, 2, 25),
            later
        );

        row.OwedFrom.Should().Be(new DateOnly(2026, 2, 1));
        row.OwedThrough.Should().Be(new DateOnly(2026, 2, 25));
        row.OwedSince.Should().Be(earlier);
        row.LastConflictDate.Should().BeNull();
        row.UpdatedAt.Should().Be(later);
    }

    [Fact]
    public void RecentSessionCutoff_SkipsWeekendsAndHolidays()
    {
        // Monday 2026-03-30, 5 trading sessions back: Mon 30, Fri 27, Thu 26, Wed 25, Tue 24.
        var cutoff = FinraListingCoverageCoordinator.RecentSessionCutoff(
            new DateOnly(2026, 3, 30),
            5
        );

        cutoff.Should().Be(new DateOnly(2026, 3, 24));
    }

    [Fact]
    public void IsDeepDrainDue_WaitsForCoalesceWindowOnDeepDebtOnly()
    {
        var now = new DateTime(2026, 3, 30, 20, 0, 0, DateTimeKind.Utc);
        var floor = new DateOnly(2025, 1, 2);
        var recentCutoff = new DateOnly(2026, 3, 20);
        var recentOnly = new FinraListingCoverage
        {
            OwedFrom = new DateOnly(2026, 3, 20),
            OwedThrough = new DateOnly(2026, 3, 30),
            OwedSince = now.AddDays(-10),
        };
        var deepYoung = new FinraListingCoverage
        {
            OwedFrom = new DateOnly(2026, 1, 2),
            OwedThrough = new DateOnly(2026, 3, 19),
            OwedSince = now.AddDays(-6),
        };
        var deepMature = new FinraListingCoverage
        {
            OwedFrom = new DateOnly(2026, 1, 2),
            OwedThrough = new DateOnly(2026, 3, 19),
            OwedSince = now.AddDays(-7),
        };

        FinraListingCoverageCoordinator
            .IsDeepDrainDue([recentOnly, deepYoung], floor, recentCutoff, now, coalesceDays: 7)
            .Should()
            .BeFalse();
        FinraListingCoverageCoordinator
            .IsDeepDrainDue([recentOnly, deepYoung, deepMature], floor, recentCutoff, now, 7)
            .Should()
            .BeTrue();
    }

    [Fact]
    public void AdvanceDailyCursor_ClearsWhenOnlyWeekendDaysRemain()
    {
        var now = new DateTime(2026, 3, 30, 20, 0, 0, DateTimeKind.Utc);
        // Saturday 2026-03-21..Monday 2026-03-23: after processing Monday, only Sat/Sun remain.
        var row = new FinraListingCoverage
        {
            OwedFrom = new DateOnly(2026, 3, 21),
            OwedThrough = new DateOnly(2026, 3, 23),
            OwedSince = now.AddDays(-1),
        };

        var advanced = FinraListingCoverageCoordinator.AdvanceDailyCursor(
            row,
            new DateOnly(2026, 3, 23),
            new DateOnly(2026, 1, 2),
            now
        );

        advanced.Should().BeTrue();
        row.OwedFrom.Should().BeNull();
        row.OwedThrough.Should().BeNull();
        row.OwedSince.Should().BeNull();
    }

    [Fact]
    public void AdvanceWeeklyCursor_ClearsWhenNextWeekFallsBelowStartWeek()
    {
        var now = new DateTime(2026, 3, 30, 20, 0, 0, DateTimeKind.Utc);
        var startWeek = new DateOnly(2026, 3, 9);
        var row = new FinraListingCoverage
        {
            OwedFrom = new DateOnly(2026, 3, 3),
            OwedThrough = new DateOnly(2026, 3, 16),
            OwedSince = now,
        };

        FinraListingCoverageCoordinator
            .AdvanceWeeklyCursor(row, new DateOnly(2026, 3, 16), startWeek, now)
            .Should()
            .BeTrue();
        row.OwedThrough.Should().Be(new DateOnly(2026, 3, 9));

        FinraListingCoverageCoordinator
            .AdvanceWeeklyCursor(row, new DateOnly(2026, 3, 9), startWeek, now)
            .Should()
            .BeTrue();
        row.OwedFrom.Should().BeNull();
        row.OwedThrough.Should().BeNull();
        row.OwedSince.Should().BeNull();
    }

    [Fact]
    public void AdvanceWeeklyCursor_SkipsUnpublishedTrailingWeeksWithoutPinning()
    {
        var now = new DateTime(2026, 3, 30, 20, 0, 0, DateTimeKind.Utc);
        var startWeek = new DateOnly(2026, 3, 2);
        var row = new FinraListingCoverage
        {
            OwedFrom = new DateOnly(2026, 3, 2),
            OwedThrough = new DateOnly(2026, 3, 30),
            OwedSince = now,
        };
        var unpublished = new HashSet<DateOnly> { new(2026, 3, 30), new(2026, 3, 23) };

        FinraListingCoverageCoordinator
            .AdvanceWeeklyCursor(row, new DateOnly(2026, 3, 16), startWeek, now, unpublished)
            .Should()
            .BeTrue();
        row.OwedThrough.Should().Be(new DateOnly(2026, 3, 9));
    }
}
