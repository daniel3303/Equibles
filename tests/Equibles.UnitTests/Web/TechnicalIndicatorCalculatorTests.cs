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
    public void Compute_Atr_ReadsTwentyPeriodsBeforeTheRange()
    {
        var bars = Bars(260);
        var result = TechnicalIndicatorCalculator.Compute(Requests("atr(10)"), bars, 220, null)[0];

        var expected = TechnicalIndicatorService.ComputeAtr(
            bars.Skip(20).Select(bar => bar.High).ToList(),
            bars.Skip(20).Select(bar => bar.Low).ToList(),
            bars.Skip(20).Select(bar => bar.Close).ToList(),
            10
        );
        result.SliceStart.Should().Be(20);
        result.Values[0].Skip(220).Should().Equal(expected.Skip(200));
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

    // A coin priced in millionths of a dollar, traded in hundred-millionths, is the stock series divided down; the
    // calculator scales it back past the formulas' rounding, so each column is the stock's divided by the powers it
    // moves with, and says how many more decimals it carries.
    [Fact]
    public void Compute_ASubCentSeriesWithFractionalVolume_IsTheWholeSeriesScaledDown()
    {
        var records = Bars(300);
        var requests = TechnicalIndicatorCatalog
            .All.Select(definition => new TechnicalIndicatorRequest(
                definition,
                definition.Parameters.Select(parameter => parameter.Default).ToList()
            ))
            .ToList();
        var coin = records
            .Select(record => new TechnicalIndicatorBar(
                record.Date,
                record.Open / 1_000_000m,
                record.High / 1_000_000m,
                record.Low / 1_000_000m,
                record.Close / 1_000_000m,
                record.Volume / 100_000_000m
            ))
            .ToList();

        var stock = TechnicalIndicatorCalculator.Compute(requests, records, 280, null);
        var scaled = TechnicalIndicatorCalculator.Compute(
            requests,
            coin,
            280,
            null,
            new TechnicalIndicatorSeriesTraits(PriceDecimals: 8, VolumeDecimals: 8)
        );

        for (var r = 0; r < requests.Count; r++)
        {
            var outputs = requests[r].Definition.Outputs;
            for (var line = 0; line < outputs.Count; line++)
            {
                var exponent = 6 * outputs[line].PriceScaling + 8 * outputs[line].VolumeScaling;
                scaled[r].ExtraDecimals[line].Should().Be(exponent, requests[r].Key);
                var factor = exponent >= 0 ? Ten(exponent) : 1m / Ten(-exponent);
                scaled[r]
                    .Values[line]
                    .Select(value => value * factor)
                    .Should()
                    .Equal(stock[r].Values[line], $"{requests[r].Key} {outputs[line].Key}");
            }
        }
    }

    // A series quoted to two price decimals with volumes to eight computes every column as the stock series does, to the
    // stock's four decimals or more: ease of movement divides by volume, so scaling volumes up alone would round it to
    // nothing, and a running volume total carries the volume decimals besides.
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public void Compute_VolumesWithDecimals_LeaveEveryColumnAsTheStockComputesIt(int? priceDecimals)
    {
        var records = Bars(300);
        foreach (var record in records)
            record.Volume *= 300;
        var requests = TechnicalIndicatorCatalog
            .All.Select(definition => new TechnicalIndicatorRequest(
                definition,
                definition.Parameters.Select(parameter => parameter.Default).ToList()
            ))
            .ToList();
        var bars = records
            .Select(record => new TechnicalIndicatorBar(
                record.Date,
                record.Open,
                record.High,
                record.Low,
                record.Close,
                record.Volume
            ))
            .ToList();

        var stock = TechnicalIndicatorCalculator.Compute(requests, records, 280, null);
        var coin = TechnicalIndicatorCalculator.Compute(
            requests,
            bars,
            280,
            null,
            new TechnicalIndicatorSeriesTraits(PriceDecimals: priceDecimals, VolumeDecimals: 8)
        );

        for (var r = 0; r < requests.Count; r++)
        {
            coin[r].ExtraDecimals.Should().OnlyContain(extra => extra >= 0, requests[r].Key);
            for (var line = 0; line < coin[r].Values.Count; line++)
                coin[r]
                    .Values[line]
                    .Zip(stock[r].Values[line])
                    .Should()
                    .OnlyContain(
                        pair =>
                            pair.First == null
                                ? pair.Second == null
                                : pair.Second != null
                                    && Math.Abs(pair.First.Value - pair.Second.Value) <= 0.00005m,
                        $"{requests[r].Key} line {line}"
                    );
        }
    }

    // A volume too large to carry all its decimals keeps fewer, so a running total still fits a long.
    [Fact]
    public void Compute_AVolumeTooLargeForItsDecimals_KeepsFewerAndStaysExact()
    {
        var records = Bars(60);
        foreach (var record in records)
            record.Volume *= 1_000_000_000L;
        var bars = records
            .Select(record => new TechnicalIndicatorBar(
                record.Date,
                record.Open,
                record.High,
                record.Low,
                record.Close,
                record.Volume
            ))
            .ToList();

        var stock = TechnicalIndicatorCalculator.Compute(Requests("obv"), records, 0, null);
        var coin = TechnicalIndicatorCalculator.Compute(
            Requests("obv"),
            bars,
            0,
            null,
            new TechnicalIndicatorSeriesTraits(VolumeDecimals: 8)
        );

        coin[0].Values[0].Should().Equal(stock[0].Values[0]);
        coin[0].ExtraDecimals[0].Should().BeLessThan(8);
    }

    // A market that trades every day annualises over 365 days, not a stock market's 252 sessions.
    [Fact]
    public void Compute_HistoricalVolatility_AnnualisesOverTheSeriesSessions()
    {
        var records = Bars(80);
        var bars = records
            .Select(record => new TechnicalIndicatorBar(
                record.Date,
                record.Open,
                record.High,
                record.Low,
                record.Close,
                record.Volume
            ))
            .ToList();

        var stock = TechnicalIndicatorCalculator.Compute(Requests("hv"), records, 40, null);
        var daily = TechnicalIndicatorCalculator.Compute(
            Requests("hv"),
            bars,
            40,
            null,
            new TechnicalIndicatorSeriesTraits(SessionsPerYear: 365)
        );

        var ratio = daily[0].Values[0][^1]!.Value / stock[0].Values[0][^1]!.Value;
        ratio.Should().BeApproximately((decimal)Math.Sqrt(365.0 / 252), 0.0002m);
    }

    // A stored open, high or low of 0 is a price nobody published. A window that holds such a day has no high-low range.
    [Fact]
    public void Compute_AWindowHoldingADayWithoutItsRange_LeavesThoseValuesOut()
    {
        var known = TechnicalIndicatorCalculator.Compute(Requests("willr(5)"), Bars(40), 4, null)[
            0
        ];

        var result = TechnicalIndicatorCalculator.Compute(
            Requests("willr(5)"),
            WithoutRange(Bars(40), 20),
            4,
            null
        )[0];

        result.Values[0].Skip(20).Take(5).Should().OnlyContain(value => value == null);
        result.Values[0].Take(20).Should().Equal(known.Values[0].Take(20));
        result.Values[0].Skip(25).Should().Equal(known.Values[0].Skip(25));
        (result.RangeCut, known.RangeCut).Should().Be((true, false));
    }

    [Fact]
    public void Compute_ARecursiveIndicatorAfterADayWithoutItsRange_RestartsThereAndCountsOnceItsWarmupFits()
    {
        var bars = Bars(300);
        var known = TechnicalIndicatorCalculator.Compute(Requests("atr(5)"), bars, 100, null)[0];

        var result = TechnicalIndicatorCalculator.Compute(
            Requests("atr(5)"),
            WithoutRange(Bars(300), 120, 150),
            100,
            null
        )[0];

        // atr(5) warms up on 100 bars, which never fit between the two days, so it counts from 100 after the second.
        var after = bars.Skip(151).ToList();
        var expected = TechnicalIndicatorService.ComputeAtr(
            after.Select(bar => bar.High).ToList(),
            after.Select(bar => bar.Low).ToList(),
            after.Select(bar => bar.Close).ToList(),
            5
        );
        result.Values[0].Take(120).Should().Equal(known.Values[0].Take(120));
        result.Values[0].Skip(120).Take(131).Should().OnlyContain(value => value == null);
        result.Values[0].Skip(251).Should().Equal(expected.Skip(100));
        result.RangeCut.Should().BeTrue();
    }

    [Fact]
    public void Compute_ADayWithoutItsRangeAfterASplit_CountsFromTheLaterOfTheTwo()
    {
        var bars = WithoutRange(Bars(300), 120);

        var result = TechnicalIndicatorCalculator.Compute(
            Requests("atr(5)"),
            bars,
            100,
            bars[110].Date
        )[0];

        result.Values[0].Take(221).Should().OnlyContain(value => value == null);
        result.Values[0].Skip(221).Should().OnlyContain(value => value != null);
        (result.SplitCut, result.RangeCut).Should().Be((true, true));
    }

    // The total from that day on would leave its flow out, so it is not known.
    [Fact]
    public void Compute_ARunningTotalOverADayWithoutItsRange_StopsThere()
    {
        var known = TechnicalIndicatorCalculator.Compute(Requests("adl"), Bars(40), 0, null)[0];

        var result = TechnicalIndicatorCalculator.Compute(
            Requests("adl"),
            WithoutRange(Bars(40), 20),
            0,
            null
        )[0];

        result.Values[0].Take(20).Should().Equal(known.Values[0].Take(20));
        result.Values[0].Skip(20).Should().OnlyContain(value => value == null);
    }

    // Days that only warm an indicator up are not printed, so nothing printed was left out.
    [Fact]
    public void Compute_ADayWithoutItsRangeThatNoPrintedValueReads_IsNotReportedAsACut()
    {
        var result = TechnicalIndicatorCalculator.Compute(
            Requests("willr(5)"),
            WithoutRange(Bars(40), 2),
            10,
            null
        )[0];

        result.Values[0].Skip(10).Should().OnlyContain(value => value != null);
        result.RangeCut.Should().BeFalse();
    }

    [Fact]
    public void Compute_AnIndicatorOfClosesOrVolumes_KeepsItsValuesOverADayWithoutItsRange()
    {
        var requests = Defaults().Where(request => !request.Definition.UsesRange).ToList();

        var known = TechnicalIndicatorCalculator.Compute(requests, Bars(300), 100, null);
        var result = TechnicalIndicatorCalculator.Compute(
            requests,
            WithoutRange(Bars(300), 150, 299),
            100,
            null
        );

        for (var r = 0; r < requests.Count; r++)
        {
            result[r].RangeCut.Should().BeFalse(requests[r].Key);
            for (var line = 0; line < known[r].Values.Count; line++)
                result[r].Values[line].Should().Equal(known[r].Values[line], requests[r].Key);
        }
    }

    [Fact]
    public void Compute_ASeriesWithoutAnyRange_HasNoValueOfAnIndicatorThatReadsOne()
    {
        var requests = Defaults().Where(request => request.Definition.UsesRange).ToList();

        var results = TechnicalIndicatorCalculator.Compute(
            requests,
            WithoutRange(Bars(300), Enumerable.Range(0, 300).ToArray()),
            100,
            null
        );

        results
            .Should()
            .OnlyContain(result =>
                result.RangeCut && result.Values.All(line => line.All(v => v == null))
            );
    }

    [Theory]
    [InlineData("atr")]
    [InlineData("adx")]
    [InlineData("stoch")]
    public void Compute_AWithheldOpen_LeavesAnIndicatorOfTheRangeUnchanged(string indicator)
    {
        var complete = TechnicalIndicatorCalculator.Compute(
            Requests(indicator),
            Bars(400),
            300,
            null
        )[0];
        var bars = Bars(400);
        foreach (var day in new[] { 250, 310, 399 })
            bars[day].Open = null;

        var result = TechnicalIndicatorCalculator.Compute(Requests(indicator), bars, 300, null)[0];

        result.RangeCut.Should().BeFalse();
        for (var line = 0; line < complete.Values.Count; line++)
            result.Values[line].Should().Equal(complete.Values[line]);
        result.Values[0].Skip(300).Should().OnlyContain(value => value != null);
    }

    // Day 12 trades at one price, where a stated open would read 0.
    [Fact]
    public void Compute_BalanceOfPowerOnAWithheldOpen_HasNoValueThatDayOnly()
    {
        var bars = Bars(20);
        bars[10].Open = null;
        (bars[12].Open, bars[12].High, bars[12].Low) = (null, bars[12].Close, bars[12].Close);

        var result = TechnicalIndicatorCalculator.Compute(Requests("bop"), bars, 0, null)[0];

        result.RangeCut.Should().BeTrue();
        for (var day = 0; day < bars.Count; day++)
            (result.Values[0][day] == null).Should().Be(day is 10 or 12, "day {0}", day);
    }

    private static decimal Ten(int power) =>
        Enumerable.Repeat(10m, power).Aggregate(1m, (x, y) => x * y);

    private static List<TechnicalIndicatorRequest> Defaults() =>
        TechnicalIndicatorCatalog
            .All.Select(definition => new TechnicalIndicatorRequest(
                definition,
                definition.Parameters.Select(parameter => parameter.Default).ToList()
            ))
            .ToList();

    private static List<EquityDailyStockPrice> WithoutRange(
        List<EquityDailyStockPrice> bars,
        params int[] days
    )
    {
        foreach (var day in days)
            (bars[day].Open, bars[day].High, bars[day].Low) = (0m, 0m, 0m);
        return bars;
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
