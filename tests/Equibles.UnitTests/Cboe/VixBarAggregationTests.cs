using Equibles.Cboe.Data.Models;
using Equibles.Cboe.Mcp.Aggregation;

namespace Equibles.UnitTests.Cboe;

/// <summary>
/// Pins the weekly and monthly VIX roll-up: first open, highest high, lowest low, last close,
/// dated by the last session, and Partial only when the requested window cuts a period's
/// weekdays or the period's last session is not stored yet.
/// </summary>
public class VixBarAggregationTests
{
    // A newest stored session after every period in a test, so only the window decides Partial there.
    private static readonly DateOnly Settled = new(2027, 6, 1);

    private static CboeVixDaily Day(
        DateOnly date,
        decimal open,
        decimal high,
        decimal low,
        decimal close
    ) =>
        new()
        {
            Date = date,
            Open = open,
            High = high,
            Low = low,
            Close = close,
        };

    [Theory]
    [InlineData(null, VixBarInterval.Daily)]
    [InlineData("", VixBarInterval.Daily)]
    [InlineData("daily", VixBarInterval.Daily)]
    [InlineData(" Weekly ", VixBarInterval.Weekly)]
    [InlineData("1wk", VixBarInterval.Weekly)]
    [InlineData("1mo", VixBarInterval.Monthly)]
    [InlineData("MONTHLY", VixBarInterval.Monthly)]
    public void TryParse_AcceptsTheThreeIntervals(string value, VixBarInterval expected)
    {
        VixBarAggregation.TryParse(value, out var interval).Should().BeTrue();
        interval.Should().Be(expected);
    }

    [Theory]
    [InlineData("hourly")]
    [InlineData("quarterly")]
    public void TryParse_RefusesOtherIntervals(string value)
    {
        VixBarAggregation.TryParse(value, out _).Should().BeFalse();
    }

    [Fact]
    public void Weekly_RollsUpEachIsoWeekDatedByItsLastSession()
    {
        // Monday 2026-10-12 to Friday 2026-10-16, then Monday 2026-10-19 alone.
        var daily = new[]
        {
            Day(new DateOnly(2026, 10, 16), 18m, 19m, 17m, 18.5m),
            Day(new DateOnly(2026, 10, 12), 16m, 17m, 15m, 16.5m),
            Day(new DateOnly(2026, 10, 14), 17m, 22m, 14m, 21m),
            Day(new DateOnly(2026, 10, 19), 20m, 21m, 19m, 20.5m),
        };

        var bars = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Weekly,
            new DateOnly(2026, 10, 12),
            new DateOnly(2026, 10, 23),
            Settled
        );

        bars.Should().HaveCount(2);
        var first = bars[0];
        first.PeriodStart.Should().Be(new DateOnly(2026, 10, 12));
        first.Date.Should().Be(new DateOnly(2026, 10, 16));
        first.Open.Should().Be(16m);
        first.High.Should().Be(22m);
        first.Low.Should().Be(14m);
        first.Close.Should().Be(18.5m);
        first.Partial.Should().BeFalse();

        bars[1].PeriodStart.Should().Be(new DateOnly(2026, 10, 19));
        bars[1].Date.Should().Be(new DateOnly(2026, 10, 19));
    }

    [Fact]
    public void Monthly_RollsUpEachCalendarMonth()
    {
        var daily = new[]
        {
            Day(new DateOnly(2026, 9, 1), 15m, 16m, 14m, 15.5m),
            Day(new DateOnly(2026, 9, 30), 25m, 30m, 24m, 28m),
            Day(new DateOnly(2026, 10, 1), 27m, 28m, 26m, 26.5m),
        };

        var bars = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Monthly,
            new DateOnly(2026, 9, 1),
            new DateOnly(2026, 10, 31),
            Settled
        );

        bars.Should().HaveCount(2);
        bars[0].PeriodStart.Should().Be(new DateOnly(2026, 9, 1));
        bars[0].Date.Should().Be(new DateOnly(2026, 9, 30));
        bars[0].Open.Should().Be(15m);
        bars[0].High.Should().Be(30m);
        bars[0].Low.Should().Be(14m);
        bars[0].Close.Should().Be(28m);
        bars[1].PeriodStart.Should().Be(new DateOnly(2026, 10, 1));
    }

    [Fact]
    public void Weekly_AWindowStartingMidWeek_MarksThatWeekPartial()
    {
        var daily = new[]
        {
            Day(new DateOnly(2026, 10, 14), 17m, 18m, 16m, 17.5m),
            Day(new DateOnly(2026, 10, 16), 18m, 19m, 17m, 18.5m),
        };

        var bars = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Weekly,
            new DateOnly(2026, 10, 14),
            new DateOnly(2026, 10, 18),
            Settled
        );

        bars.Should().ContainSingle().Which.Partial.Should().BeTrue();
    }

    [Fact]
    public void Weekly_AWindowStartingOnTheWeekendBefore_IsNotPartial()
    {
        var daily = new[] { Day(new DateOnly(2026, 10, 12), 16m, 17m, 15m, 16.5m) };

        var bars = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Weekly,
            new DateOnly(2026, 10, 10),
            new DateOnly(2026, 10, 18),
            Settled
        );

        bars.Should().ContainSingle().Which.Partial.Should().BeFalse();
    }

    [Fact]
    public void Monthly_AMonthWhoseLastSessionIsNotStored_IsPartialEvenWhenTheWindowCoversIt()
    {
        var daily = new[] { Day(new DateOnly(2026, 12, 1), 16m, 17m, 15m, 16.5m) };

        var bars = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Monthly,
            new DateOnly(2026, 12, 1),
            new DateOnly(2026, 12, 31),
            new DateOnly(2026, 12, 15)
        );

        bars.Should().ContainSingle().Which.Partial.Should().BeTrue();
    }

    [Fact]
    public void Weekly_OnSaturdayBeforeFridaysRowIsStored_IsPartial()
    {
        // Friday 2026-12-18 trades, but its row lands on Saturday evening: until then the newest
        // stored session is Thursday 2026-12-17, so the week must not read as settled.
        var daily = new[]
        {
            Day(new DateOnly(2026, 12, 14), 16m, 17m, 15m, 16.5m),
            Day(new DateOnly(2026, 12, 17), 17m, 18m, 16m, 17.5m),
        };

        var bars = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Weekly,
            new DateOnly(2026, 12, 14),
            new DateOnly(2026, 12, 19),
            new DateOnly(2026, 12, 17)
        );

        var bar = bars.Should().ContainSingle().Subject;
        bar.Date.Should().Be(new DateOnly(2026, 12, 17));
        bar.Partial.Should().BeTrue();
    }

    [Fact]
    public void Weekly_OnceFridaysRowIsStored_IsSettled()
    {
        var daily = new[]
        {
            Day(new DateOnly(2026, 12, 14), 16m, 17m, 15m, 16.5m),
            Day(new DateOnly(2026, 12, 18), 17m, 18m, 16m, 17.5m),
        };

        var bars = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Weekly,
            new DateOnly(2026, 12, 14),
            new DateOnly(2026, 12, 19),
            new DateOnly(2026, 12, 18)
        );

        bars.Should().ContainSingle().Which.Partial.Should().BeFalse();
    }

    [Fact]
    public void Weekly_EndingOnAHoliday_SettlesOnceTheNextSessionIsStored()
    {
        // Good Friday 2026-04-03 has no session, so the week's newest row is Thursday.
        var daily = new[] { Day(new DateOnly(2026, 4, 2), 16m, 17m, 15m, 16.5m) };

        var waiting = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Weekly,
            new DateOnly(2026, 3, 30),
            new DateOnly(2026, 4, 5),
            new DateOnly(2026, 4, 2)
        );
        var settled = VixBarAggregation.Aggregate(
            daily,
            VixBarInterval.Weekly,
            new DateOnly(2026, 3, 30),
            new DateOnly(2026, 4, 5),
            new DateOnly(2026, 4, 6)
        );

        waiting.Should().ContainSingle().Which.Partial.Should().BeTrue();
        settled.Should().ContainSingle().Which.Partial.Should().BeFalse();
    }
}
