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

    private static decimal Ten(int power) =>
        Enumerable.Repeat(10m, power).Aggregate(1m, (x, y) => x * y);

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
