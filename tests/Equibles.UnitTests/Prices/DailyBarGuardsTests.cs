using Equibles.Prices.Data.Prices;

namespace Equibles.UnitTests.Prices;

/// <summary>
/// Pins the write guards every daily-bar writer shares, so a second source cannot store a bar
/// the daily price lane would refuse or reconcile one on a different split basis.
/// </summary>
public class DailyBarGuardsTests
{
    private static readonly DateOnly Today = new(2026, 9, 16);

    [Fact]
    public void MaxPriceValue_IsTheStoredPrecisionCeiling()
    {
        DailyBarGuards.MaxPriceValue.Should().Be(99_999_999_999_999.9999m);
        DailyBarGuards.ExceedsPriceRange(DailyBarGuards.MaxPriceValue).Should().BeFalse();
        DailyBarGuards.ExceedsPriceRange(DailyBarGuards.MaxPriceValue + 0.0001m).Should().BeTrue();
        DailyBarGuards.ExceedsPriceRange(-DailyBarGuards.MaxPriceValue - 1m).Should().BeTrue();
    }

    [Theory]
    [InlineData(10, 12, 9, 11, true)]
    [InlineData(10, 10, 10, 10, true)]
    [InlineData(0, 12, 9, 11, false)]
    [InlineData(10, 12, 0, 11, false)]
    [InlineData(10, 9, 8, 8.5, false)]
    [InlineData(10, 12, 9, 13, false)]
    [InlineData(10, 12, 11, 11, false)]
    [InlineData(10, 12, 9, 8, false)]
    public void IsValidOhlc_RequiresPositivePricesBracketedByHighAndLow(
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        bool expected
    )
    {
        DailyBarGuards.IsValidOhlc(open, high, low, close).Should().Be(expected);
    }

    // Recorded daily bars whose stated close or open lies outside the day's trades.
    [Theory]
    [InlineData(13.782, 13.782, 13.782, 13.802, true, "one traded price, close 0.14% above it")]
    [InlineData(105.405, 105.452, 105.241, 105.558, true, "close 0.1% above the range")]
    [InlineData(6.521, 6.521, 6.497, 6.443, true, "close 0.84% below the range")]
    [InlineData(3.755, 3.755, 3.755, 3.595, false, "close 4.5% below the only price")]
    [InlineData(3.49, 3.49, 3.49, 3.88, false, "close 10% above the only price")]
    [InlineData(69.79, 70.01, 66.83, 72.70, false, "a bad print, 3.7% above the range")]
    [InlineData(2.65, 2.605, 2.505, 2.56, false, "only the open lies outside")]
    [InlineData(4.915, 4.91, 4.90, 4.915, false, "open and close both lie outside")]
    public void IsValidPublishedOhlc_AdmitsOnlyACloseJustOutsideTheTradedRange(
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        bool expected,
        string bar
    )
    {
        DailyBarGuards.IsValidPublishedOhlc(open, high, low, close).Should().Be(expected, bar);
        DailyBarGuards
            .IsValidPublishedCandle(open, high, low, close, 100)
            .Should()
            .Be(expected, bar);
        DailyBarGuards
            .IsValidCandle(open, high, low, close, 100)
            .Should()
            .BeFalse("a candle built from trades holds its own close: {0}", bar);
    }

    [Theory]
    [InlineData(100, 99, true)]
    [InlineData(100, 98.9999, false)]
    public void IsValidPublishedOhlc_MeasuresTheExcessAgainstTheClose(
        decimal close,
        decimal high,
        bool expected
    ) => DailyBarGuards.IsValidPublishedOhlc(98, high, 97, close).Should().Be(expected);

    [Fact]
    public void IsValidPublishedCandle_KeepsEveryOtherRuleOfTheStore()
    {
        DailyBarGuards.IsValidPublishedCandle(10, 12, 9, 11, 0).Should().BeTrue();
        DailyBarGuards.IsValidPublishedCandle(10, 12, 9, 11, -1).Should().BeFalse();
        DailyBarGuards.IsValidPublishedCandle(10, 12, 9, 0, 1).Should().BeFalse();
        DailyBarGuards.IsValidPublishedCandle(0, 12, 9, 11, 1).Should().BeFalse();
        DailyBarGuards.IsValidPublishedCandle(10, 9, 9.5m, 9.2m, 1).Should().BeFalse();
        DailyBarGuards
            .IsValidPublishedCandle(10, DailyBarGuards.MaxPriceValue + 1m, 9, 11, 1)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(101, 100, 98, 100, 500, true, "open exactly 1% of the close above the high")]
    [InlineData(101.01, 100, 98, 100, 500, false, "open beyond 1% of the close above the high")]
    [InlineData(97, 100, 98, 100, 500, true, "open exactly 1% of the close below the low")]
    [InlineData(96.99, 100, 98, 100, 500, false, "open beyond 1% of the close below the low")]
    [InlineData(10.05, 10, 10, 10, 500, true, "one traded price, open 0.5% above it")]
    [InlineData(10000, 100, 98, 100, 500, false, "open a hundred times the day's prices")]
    [InlineData(100.5, 100, 98, 100, 0, false, "no volume")]
    [InlineData(100.5, 100, 98, 100, -1, false, "negative volume")]
    [InlineData(100.5, 100, 98, 100.2, 500, false, "close above the high as well")]
    [InlineData(100.5, 100, 98, 97.9, 500, false, "close below the low as well")]
    [InlineData(99, 100, 98, 100, 500, false, "open inside the range")]
    [InlineData(100, 100, 98, 99, 500, false, "open at the high")]
    [InlineData(98, 100, 98, 99, 500, false, "open at the low")]
    [InlineData(0, 0.001, 0.001, 0.001, 500, false, "no open stated")]
    [InlineData(100.5, 98, 100, 99, 500, false, "high below the low")]
    public void IsValidWithheldOpenCandidate_AdmitsOnlyAnOpenJustOutsideAnOtherwiseSoundBar(
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        long volume,
        bool expected,
        string bar
    )
    {
        DailyBarGuards
            .IsValidWithheldOpenCandidate(open, high, low, close, volume)
            .Should()
            .Be(expected, bar);
    }

    [Fact]
    public void IsValidWithheldOpenCandidate_RefusesPricesTheStoreCannotHold()
    {
        const decimal max = DailyBarGuards.MaxPriceValue;

        DailyBarGuards
            .IsValidWithheldOpenCandidate(max, max - 1m, max - 2m, max - 1m, 1)
            .Should()
            .BeTrue();
        DailyBarGuards
            .IsValidWithheldOpenCandidate(max + 1m, max, max - 2m, max, 1)
            .Should()
            .BeFalse();
        DailyBarGuards
            .IsValidWithheldOpenCandidate(decimal.MaxValue, 100, 98, 100, 1)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(100, 98, 99, 500, true)]
    [InlineData(100, 100, 100, 500, true)]
    [InlineData(100, 98, 99, 0, false)]
    [InlineData(100, 98, 100.01, 500, false)]
    [InlineData(100, 98, 97.99, 500, false)]
    [InlineData(100, 0, 99, 500, false)]
    [InlineData(0, 0, 0, 500, false)]
    [InlineData(100000000000000, 98, 99, 500, false)]
    public void IsValidStoredWithheldOpenBar_RequiresATradedCloseInsideItsRange(
        decimal high,
        decimal low,
        decimal close,
        long volume,
        bool expected
    ) =>
        DailyBarGuards.IsValidStoredWithheldOpenBar(high, low, close, volume).Should().Be(expected);

    [Fact]
    public void IsValidCandle_AlsoRefusesNegativeVolumeAndOverflow()
    {
        DailyBarGuards.IsValidCandle(10, 12, 9, 11, 0).Should().BeTrue();
        DailyBarGuards.IsValidCandle(10, 12, 9, 11, -1).Should().BeFalse();
        DailyBarGuards
            .IsValidCandle(10, DailyBarGuards.MaxPriceValue + 1m, 9, 11, 100)
            .Should()
            .BeFalse();
    }

    [Theory]
    [InlineData(100, 100.5, true)]
    [InlineData(100, 101, true)]
    [InlineData(100, 101.01, false)]
    [InlineData(100, 80, false)]
    [InlineData(80, 100, false)]
    [InlineData(0.0050, 0.0051, true)]
    [InlineData(0, 100, false)]
    [InlineData(100, 0, false)]
    [InlineData(-1, -1, false)]
    public void IsSameSplitBasis_AcceptsOnlyMinorRevisionsInEitherDirection(
        decimal stored,
        decimal fetched,
        bool expected
    )
    {
        DailyBarGuards.IsSameSplitBasis(stored, fetched).Should().Be(expected);
    }

    [Fact]
    public void IsVolumeUpgrade_AcceptsOnlyAHigherFigure()
    {
        DailyBarGuards.IsVolumeUpgrade(1_000, 1_001).Should().BeTrue();
        DailyBarGuards.IsVolumeUpgrade(1_000, 1_000).Should().BeFalse();
        DailyBarGuards.IsVolumeUpgrade(1_000, 999).Should().BeFalse();
    }

    [Fact]
    public void IsSettledDailyBar_AcceptsOnlyDatesBeforeToday()
    {
        DailyBarGuards.IsSettledDailyBar(Today.AddDays(-1), Today).Should().BeTrue();
        DailyBarGuards.IsSettledDailyBar(Today, Today).Should().BeFalse();
        DailyBarGuards.IsSettledDailyBar(Today.AddDays(1), Today).Should().BeFalse();
    }
}
