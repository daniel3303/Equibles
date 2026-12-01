using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.Prices.Repositories.Technicals;

namespace Equibles.UnitTests.Web;

public class TechnicalIndicatorCalculatorTests
{
    private static readonly DateOnly Start = new(2025, 1, 1);

    [Fact]
    public void Compute_AnIndicatorBesideOneWithALongerWarmup_KeepsTheValuesItHasAlone()
    {
        var alone = Requests("rsi");
        var together = Requests("rsi, sma(400)");
        var aloneBars = Bars(600);

        // The longer warm-up reads 399 bars before the range; RSI alone reads 280.
        var aloneRead = aloneBars.Skip(399 - 280).ToList();
        var aloneResult = TechnicalIndicatorCalculator.Compute(alone, aloneRead, 280, null)[0];
        var togetherResult = TechnicalIndicatorCalculator.Compute(together, aloneBars, 399, null)[
            0
        ];

        togetherResult.Values[0].Skip(399).Should().Equal(aloneResult.Values[0].Skip(280));
    }

    [Fact]
    public void Compute_Atr_ReadsTwoPeriodsBeforeTheRangeAsTheOldToolDid()
    {
        var bars = Bars(60);
        var result = TechnicalIndicatorCalculator.Compute(Requests("atr(10)"), bars, 40, null)[0];

        var expected = TechnicalIndicatorService.ComputeAtr(
            bars.Skip(20).Select(bar => bar.High).ToList(),
            bars.Skip(20).Select(bar => bar.Low).ToList(),
            bars.Skip(20).Select(bar => bar.Close).ToList(),
            10
        );
        result.SliceStart.Should().Be(20);
        result.Values[0].Skip(40).Should().Equal(expected.Skip(20));
    }

    [Fact]
    public void Compute_Obv_StartsAtZeroOnTheRangesFirstDayWhateverElseWarmsUp()
    {
        var bars = Bars(80);
        var result = TechnicalIndicatorCalculator.Compute(Requests("obv, sma(50)"), bars, 49, null)[
            0
        ];

        result.Values[0].Take(49).Should().OnlyContain(value => value == null);
        result.Values[0][49].Should().Be(0m);
    }

    [Fact]
    public void Compute_AWindowReachingAcrossASplit_LeavesThoseValuesOut()
    {
        var bars = Bars(40);
        var split = bars[25].Date;

        var result = TechnicalIndicatorCalculator.Compute(Requests("sma(5)"), bars, 4, split)[0];

        // The window ending on bar 29 starts on bar 25, the split day itself; one bar earlier reaches across.
        result.SplitCut.Should().BeTrue();
        result.Values[0].Take(29).Should().OnlyContain(value => value == null);
        result.Values[0].Skip(29).Should().OnlyContain(value => value != null);
    }

    [Fact]
    public void Compute_ARecursiveIndicatorAfterASplit_RestartsThereAndCountsOnceItsWarmupFits()
    {
        var bars = Bars(100);
        var splitAt = 40;

        var result = TechnicalIndicatorCalculator.Compute(
            Requests("ema(5)"),
            bars,
            25,
            bars[splitAt].Date
        )[0];

        // ema(5) warms up on 25 bars: before the split and for its first 25 bars after it, nothing counts.
        var expected = TechnicalIndicatorService.ComputeEma(
            bars.Skip(splitAt).Select(bar => bar.Close).ToList(),
            5
        );
        result.SplitCut.Should().BeTrue();
        result.ReadsBack.Should().Be(26);
        result.Values[0].Take(splitAt + 25).Should().OnlyContain(value => value == null);
        result.Values[0].Skip(splitAt + 25).Should().Equal(expected.Skip(25));
    }

    [Fact]
    public void WarmupBars_IsTheLargestAnyIndicatorNeeds()
    {
        TechnicalIndicatorCalculator.WarmupBars(Requests("sma(50), rsi(14), obv")).Should().Be(280);
    }

    private static List<TechnicalIndicatorRequest> Requests(string text) =>
        TechnicalIndicatorParser.Parse(text).Requests;

    // A wave, so gains, losses, ranges and volumes all vary.
    private static List<EquityDailyStockPrice> Bars(int count) =>
        Enumerable
            .Range(0, count)
            .Select(i =>
            {
                var close = 100m + (decimal)Math.Round(10 * Math.Sin(i / 3.0), 2) + i * 0.1m;
                return new EquityDailyStockPrice
                {
                    Date = Start.AddDays(i),
                    Open = close - 0.5m,
                    High = close + 1.25m,
                    Low = close - 1.5m,
                    Close = close,
                    AdjustedClose = close,
                    Volume = 1_000 + i * 37 % 500,
                };
            })
            .ToList();
}
