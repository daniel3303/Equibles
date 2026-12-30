using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;

namespace Equibles.UnitTests.Prices;

/// <summary>
/// Pins what a week or month does at a split its stored history is not confirmed restated for: no bar combines the
/// two sides, the latest traded part is the default bar, and every part names its place when asked for.
/// </summary>
public class PriceBarSegmentTests
{
    // A today after every period in a test, so only the split decides Partial there.
    private static readonly DateOnly Settled = new(2027, 6, 1);

    private static EquityDailyStockPrice Bar(
        DateOnly date,
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        long volume,
        decimal? adjusted = null
    ) =>
        new()
        {
            Date = date,
            Open = open,
            High = high,
            Low = low,
            Close = close,
            AdjustedClose = adjusted ?? close,
            Volume = volume,
        };

    private static EquityDailyStockPrice Flat(DateOnly date, decimal price, long volume = 100) =>
        Bar(date, price, price, price, price, volume);

    private static DateOnly March(int day) => new(2026, 3, day);

    private static PriceBarBreak Split(DateOnly day) => new(day, PriceBarBreakKind.Split);

    private static List<PriceBar> Monthly(
        IEnumerable<EquityDailyStockPrice> daily,
        IReadOnlyCollection<DateOnly> splits,
        bool every = false,
        AdjustedCloseBoundary? adjustedCloses = null
    ) =>
        PriceBarAggregation.Aggregate(
            daily,
            PriceBarInterval.Monthly,
            new DateOnly(2026, 1, 1),
            new DateOnly(2026, 12, 31),
            Settled,
            adjustedCloses,
            splits == null ? null : PriceBarBreak.Splits(splits).ToList(),
            every
        );

    // A 1-for-200 consolidation: sub-cent prices with a huge volume on one side, dollars with a small one on the other.
    private static readonly EquityDailyStockPrice[] Consolidation =
    [
        Bar(March(20), 0.0082m, 0.0083m, 0.0072m, 0.0073m, 1_400_000_000),
        Bar(March(2), 1.1m, 1.2m, 0.9m, 1m, 500_000),
        Bar(March(23), 1.46m, 1.52m, 1.31m, 1.46m, 260_000),
        Bar(March(24), 1.23m, 1.23m, 1.08m, 1.1m, 370_000),
    ];

    [Fact]
    public void Default_KeepsOnlyTheSessionsFromTheSplitOn()
    {
        Monthly(Consolidation, [March(23)])
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                new PriceBar(
                    March(24),
                    March(1),
                    1.46m,
                    1.52m,
                    1.08m,
                    1.1m,
                    1.1m,
                    630_000,
                    true
                )
                {
                    Segment = new PriceBarSegment(March(23), 2, 2, Split(March(23)), null),
                }
            );
    }

    [Fact]
    public void EverySegment_ListsBothSidesWithTheirOwnRangeAndVolume()
    {
        var bars = Monthly(Consolidation, [March(23)], every: true);

        bars.Should().HaveCount(2);
        bars[0]
            .Should()
            .Be(
                new PriceBar(
                    March(20),
                    March(1),
                    1.1m,
                    1.2m,
                    0.0072m,
                    0.0073m,
                    0.0073m,
                    1_400_500_000,
                    true
                )
                {
                    Segment = new PriceBarSegment(March(2), 1, 2, null, Split(March(23))),
                }
            );
        bars[1].Should().Be(Monthly(Consolidation, [March(23)]).Single());
    }

    // The two splits of the untraded stretch cut once, and each side names the split nearest to it.
    [Fact]
    public void SeveralSplits_CutOnceForEachGapBetweenTradedSessions()
    {
        var daily = new[]
        {
            Flat(March(2), 1m),
            Flat(March(5), 2m),
            Flat(March(16), 30m),
            Flat(March(25), 400m),
            Flat(March(26), 410m),
        };
        DateOnly[] splits = [March(24), March(6), March(12), March(12)];

        Monthly(daily, splits, every: true)
            .Select(bar => (bar.Date, bar.Segment))
            .Should()
            .Equal(
                (March(5), new PriceBarSegment(March(2), 1, 3, null, Split(March(6)))),
                (March(16), new PriceBarSegment(March(16), 2, 3, Split(March(12)), Split(March(24)))),
                (March(26), new PriceBarSegment(March(25), 3, 3, Split(March(24)), null))
            );
        Monthly(daily, splits).Single().Segment.Number.Should().Be(3);
    }

    // The first session on or after the split trades on the new basis, whether or not the split day itself traded.
    [Theory]
    [InlineData(9, 9)]
    [InlineData(7, 9)]
    [InlineData(10, 10)]
    public void TheSplitDay_BelongsToTheNewSide(int splitDay, int firstSession)
    {
        var daily = new[] { Flat(March(6), 1m), Flat(March(9), 10m), Flat(March(10), 11m) };

        Monthly(daily, [March(splitDay)])
            .Single()
            .Segment.FirstSession.Should()
            .Be(March(firstSession));
    }

    // Trades on one side only sit on one basis: the bar is whole, so it is neither named a part nor made partial.
    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    [InlineData(27)]
    public void ASplitWithSessionsOnOneSideOnly_LeavesTheBarWhole(int splitDay)
    {
        var daily = new[] { Flat(March(2), 1m), Flat(March(26), 2m) };

        var bar = Monthly(daily, [March(splitDay)], every: true).Single();

        bar.Should().Be(Monthly(daily, null).Single());
        bar.Segment.Should().BeNull();
        bar.Partial.Should().BeFalse();
    }

    [Fact]
    public void PeriodsTheSplitDoesNotDivide_AreUnchanged()
    {
        var daily = new[]
        {
            Flat(new DateOnly(2026, 2, 27), 1m),
            Flat(March(2), 1m),
            Flat(March(24), 10m),
            Flat(new DateOnly(2026, 4, 1), 11m),
            Flat(new DateOnly(2026, 4, 30), 12m),
        };

        var plain = Monthly(daily, []);
        var cut = Monthly(daily, [March(24)], every: true);

        cut.Should().HaveCount(4);
        cut[0].Should().Be(plain[0]);
        cut[^1].Should().Be(plain[^1]);
        cut.Select(bar => bar.Partial).Should().Equal(false, true, true, false);
        cut.Select(bar => bar.Date).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Weekly_CutsTheIsoWeekAcrossAMonthEnd()
    {
        // Monday 2026-03-30 to Friday 2026-04-03 is one ISO week; the split takes effect on the Wednesday.
        var daily = new[]
        {
            Flat(March(30), 1m, 1_000),
            Flat(March(31), 1m, 1_000),
            Flat(new DateOnly(2026, 4, 1), 10m, 10),
            Flat(new DateOnly(2026, 4, 3), 12m, 20),
        };

        var bar = PriceBarAggregation
            .Aggregate(
                daily,
                PriceBarInterval.Weekly,
                March(30),
                new DateOnly(2026, 4, 3),
                Settled,
                breaks: [Split(new DateOnly(2026, 4, 1))]
            )
            .Single();

        bar.PeriodStart.Should().Be(March(30));
        (bar.Open, bar.Low, bar.Close, bar.Volume).Should().Be((10m, 10m, 12m, 30L));
        bar.Partial.Should().BeTrue();
    }

    [Fact]
    public void EachSegment_TakesItsOwnLastAdjustedClose()
    {
        var daily = new[]
        {
            Bar(March(3), 2m, 2m, 2m, 2m, 10, adjusted: -1m),
            Bar(March(24), 20m, 20m, 20m, 20m, 10, adjusted: 19m),
        };

        Monthly(daily, [March(24)], every: true, new AdjustedCloseBoundary(March(3)))
            .Select(bar => bar.AdjustedClose)
            .Should()
            .Equal(null, 19m);
    }

    private static PriceBarBreak Discrepancy(DateOnly day) =>
        new(day, PriceBarBreakKind.PriceDiscrepancy);

    private static List<PriceBar> EveryPart(
        IEnumerable<EquityDailyStockPrice> daily,
        params PriceBarBreak[] breaks
    ) =>
        PriceBarAggregation.Aggregate(
            daily,
            PriceBarInterval.Monthly,
            March(1),
            March(31),
            Settled,
            breaks: breaks,
            includeAllSegments: true
        );

    // A week across New Year whose last session alone opens a new level: the default bar is that one session.
    [Fact]
    public void Weekly_DiscrepancyOnTheLastSession_KeepsThatSessionAndNamesNoSplit()
    {
        var opens = new DateOnly(2026, 1, 2);
        var daily = new[]
        {
            Bar(new DateOnly(2025, 12, 29), 3.5m, 3.6m, 3.4m, 3.5m, 30_000),
            Bar(new DateOnly(2025, 12, 31), 3.3m, 3.3m, 3m, 3.2m, 40_000),
            Bar(opens, 21.8m, 23m, 21.5m, 22.7m, 2_700),
        };

        var bar = PriceBarAggregation
            .Aggregate(
                daily,
                PriceBarInterval.Weekly,
                new DateOnly(2025, 12, 29),
                opens,
                Settled,
                breaks: [Discrepancy(opens)]
            )
            .Single();

        (bar.Open, bar.High, bar.Low, bar.Close, bar.Volume)
            .Should()
            .Be((21.8m, 23m, 21.5m, 22.7m, 2_700L));
        bar.Partial.Should().BeTrue();
        bar.Segment.Should().Be(new PriceBarSegment(opens, 2, 2, Discrepancy(opens), null));
    }

    // One stray session between two levels: each step is its own break, and the sessions beside it are not rejoined.
    [Fact]
    public void ConsecutiveDiscrepancies_LeaveTheStraySessionAPartOfItsOwn()
    {
        var daily = new[]
        {
            Flat(March(11), 0.05m, 70_000),
            Flat(March(12), 0.007m, 1),
            Flat(March(13), 0.04m, 9_000),
            Flat(March(16), 0.041m, 8_000),
        };

        EveryPart(daily, Discrepancy(March(13)), Discrepancy(March(12)))
            .Select(bar => (bar.Date, bar.Volume, bar.Segment.PrecedingBreak, bar.Segment.FollowingBreak))
            .Should()
            .Equal(
                (March(11), 70_000L, null, Discrepancy(March(12))),
                (March(12), 1L, Discrepancy(March(12)), Discrepancy(March(13))),
                (March(16), 17_000L, Discrepancy(March(13)), null)
            );
    }

    // The split took effect on a day without trades and the discrepancy is dated by the next session: one cut, one name.
    [Fact]
    public void SplitAndDiscrepancyBetweenTheSameSessions_CutOnceAndNameTheSplit()
    {
        var daily = new[] { Flat(March(6), 1m), Flat(March(9), 10m), Flat(March(10), 11m) };

        EveryPart(daily, Discrepancy(March(9)), Split(March(7)))
            .Select(bar => (bar.Date, bar.Segment.PrecedingBreak, bar.Segment.FollowingBreak))
            .Should()
            .Equal(
                (March(6), null, Split(March(7))),
                (March(10), Split(March(7)), null)
            );
    }

    [Fact]
    public void SplitAndDiscrepancyOnDifferentDays_EachKeepsItsOwnName()
    {
        var daily = new[] { Flat(March(2), 1m), Flat(March(9), 10m), Flat(March(20), 40m) };

        EveryPart(daily, Split(March(9)), Discrepancy(March(20)))[1]
            .Segment.Should()
            .Be(new PriceBarSegment(March(9), 2, 3, Split(March(9)), Discrepancy(March(20))));
    }

    // A step nobody confirmed is not a break, however large.
    [Fact]
    public void AnUnconfirmedStep_LeavesTheBarWhole()
    {
        EveryPart([Flat(March(2), 1m), Flat(March(31), 500m)])
            .Should()
            .ContainSingle()
            .Which.Segment.Should()
            .BeNull();
    }
}
