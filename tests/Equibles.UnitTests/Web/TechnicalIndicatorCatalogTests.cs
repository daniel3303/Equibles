using Equibles.Prices.Repositories.Technicals;

namespace Equibles.UnitTests.Web;

// What every catalogue entry promises the calculator: its first value lands exactly where its warm-up says, a windowed
// value reads nothing older than its ReadsBack, and no input shape throws. The calculator and the split cut rely on
// all three, so a new entry is checked here without a test of its own.
public class TechnicalIndicatorCatalogTests
{
    public static TheoryData<string> Ids =>
        new(TechnicalIndicatorCatalog.All.Select(entry => entry.Id));

    // Every entry at its defaults, plus multi-parameter windows where a parameter other than the default's longest
    // sets the look-back.
    public static TheoryData<string> Specs =>
        new(
            TechnicalIndicatorCatalog
                .All.Select(entry => entry.Id)
                .Concat([
                    "stoch(5,20)",
                    "ichimoku(9,70,52,26)",
                    "coppock(10,11,14)",
                    "kst(40,15,20,30,10,10,10,15,9)",
                    "kst(10,15,20,30,10,10,40,15,9)",
                    "pivots(5)",
                    "camarilla(20)",
                ])
        );

    [Theory]
    [MemberData(nameof(Specs))]
    public void AnEntry_HasEveryValueOnceItsWarmupFits(string spec)
    {
        var request = Request(spec);
        var bars = Bars(request.WarmupBars + 1);

        var values = request.Definition.Compute(bars, request.Arguments);

        values
            .Should()
            .OnlyContain(
                line => line[line.Count - 1] != null,
                $"{spec} warms up in {request.WarmupBars} bars"
            );
        if (request.ReadsBack != null && request.WarmupBars > 0)
        {
            var shorter = request.Definition.Compute(Bars(request.WarmupBars), request.Arguments);
            shorter
                .Should()
                .Contain(
                    line => line[line.Count - 1] == null,
                    $"{spec} needs all {request.WarmupBars + 1} bars"
                );
        }
    }

    [Theory]
    [MemberData(nameof(Specs))]
    public void AWindowedEntry_ReadsNothingOlderThanItsReadsBack(string spec)
    {
        var request = Request(spec);
        if (request.ReadsBack is not { } readsBack)
            return;
        var bars = Bars(readsBack + 20);
        var older = new TechnicalIndicatorInput(
            bars.Opens.Select((open, i) => i < 20 ? open * 2 : open).ToList(),
            bars.Highs.Select((high, i) => i < 20 ? high * 3 : high).ToList(),
            bars.Lows.Select((low, i) => i < 20 ? low / 3 : low).ToList(),
            bars.Closes.Select((close, i) => i < 20 ? close * 2 : close).ToList(),
            bars.Volumes.Select((volume, i) => i < 20 ? volume * 5 : volume).ToList()
        );

        var values = request.Definition.Compute(bars, request.Arguments);
        var changed = request.Definition.Compute(older, request.Arguments);

        changed.Select(line => line[^1]).Should().Equal(values.Select(line => line[^1]));
    }

    // A day whose open, high and low nobody published still has its close, so an entry says whether it reads them.
    [Theory]
    [MemberData(nameof(Ids))]
    public void AnEntry_SaysWhetherItReadsTheOpenHighOrLow(string id)
    {
        var request = Request(id);
        var bars = Bars(request.WarmupBars + 40);
        var closes = bars with
        {
            Opens = [.. bars.Closes],
            Highs = bars.Closes,
            Lows = bars.Closes,
        };

        var values = request.Definition.Compute(bars, request.Arguments);
        var onCloses = request.Definition.Compute(closes, request.Arguments);

        var same = values.Zip(onCloses).All(line => line.First.SequenceEqual(line.Second));
        same.Should().Be(!request.Definition.UsesRange);
    }

    // A withheld open must cost only the entry that reads it: every other one computes the same values without it.
    [Theory]
    [MemberData(nameof(Ids))]
    public void AnEntry_ReadsAWithheldOpenOnlyWhenItSaysSo(string id)
    {
        var request = Request(id);
        var bars = Bars(request.WarmupBars + 40);
        var withheld = bars with { Opens = bars.Opens.Select(_ => (decimal?)null).ToList() };

        var values = request.Definition.Compute(bars, request.Arguments);
        var without = request.Definition.Compute(withheld, request.Arguments);

        if (request.Definition.UsesOpen)
            without.SelectMany(line => line).Should().OnlyContain(value => value == null);
        else
            without.Zip(values).Should().OnlyContain(line => line.First.SequenceEqual(line.Second));
    }

    // Every entry at its defaults, plus settings that slow a recursive one down.
    public static TheoryData<string, bool> RecursiveSpecs()
    {
        var data = new TheoryData<string, bool>();
        foreach (
            var spec in TechnicalIndicatorCatalog
                .All.Select(entry => entry.Id)
                .Concat([
                    "kama(10,3,30)",
                    "kama(30,3,30)",
                    "kama(50,3,50)",
                    "kama(10,2,100)",
                    "crsi(14,14,2)",
                    "macd(26,100,9)",
                    "tsi(40,20,13)",
                    "chandelier(50,3)",
                    "mcginley(50)",
                ])
        )
        {
            data.Add(spec, false);
            data.Add(spec, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(RecursiveSpecs))]
    public void ARecursiveEntry_OnJustItsWarmup_MatchesItsValueOnAMuchLongerHistory(
        string spec,
        bool walk
    )
    {
        var request = Request(spec);
        // A windowed entry reads nothing older, as the test above shows; a running total starts on the range's first
        // day by design.
        if (request.ReadsBack != null || request.Definition.Anchored)
            return;
        var length = request.WarmupBars * 4 + 100;
        var longer = walk ? Walk(length) : Bars(length);
        var shorter = Tail(longer, request.WarmupBars + 1);

        var expected = request.Definition.Compute(longer, request.Arguments);
        var actual = request.Definition.Compute(shorter, request.Arguments);

        for (var line = 0; line < expected.Count; line++)
        {
            // One step of the last digit the tool prints, price columns at cents: two values a hair apart can round
            // to neighbours.
            var tolerance = 1m / Ten(request.Definition.Outputs[line].Decimals ?? 2);
            actual[line][^1].Should().NotBeNull();
            actual[line]
                [^1]
                .Value.Should()
                .BeApproximately(
                    expected[line][^1].Value,
                    tolerance,
                    $"{spec} {request.Definition.Outputs[line].Key} after {request.WarmupBars} bars"
                );
        }
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void AnyInput_GivesOneValueListPerOutputAsLongAsTheBars(string id)
    {
        var request = Request(id);
        var inputs = new[] { 0, 1, 2, 5 }
            .Select(Bars)
            .Append(Flat(300, volume: 1_000))
            .Append(Flat(300, volume: 0))
            // Typical prices whose third repeats in decimal: (10.01 + 10 + 10) / 3 and (152.37 + 150.12 + 151) / 3.
            .Append(Flat(300, 1_000, high: 10.01m, low: 10m, close: 10m))
            .Append(Flat(300, 1_000, high: 152.37m, low: 150.12m, close: 151m))
            .Append(WithoutVolume(Bars(300)))
            .Append(ThenFlat(Bars(60), 300));

        foreach (var bars in inputs)
        {
            var values = request.Definition.Compute(bars, request.Arguments);

            values.Should().HaveCount(request.Definition.Outputs.Count);
            values.Should().OnlyContain(line => line.Count == bars.Closes.Count);
        }
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void AnEntryAtEveryParametersMaximum_WarmsUpWithinOneRead(string id)
    {
        var definition = TechnicalIndicatorCatalog.Find(id);
        var largest = definition.Parameters.Select(parameter => parameter.Max).ToList();

        definition
            .WarmupBars(largest)
            .Should()
            .BeLessThanOrEqualTo(TechnicalIndicatorCatalog.MaxWarmupBars);
    }

    [Theory]
    [InlineData("willr(14)", -50)]
    [InlineData("cmo(9)", 0)]
    [InlineData("dpo(21)", 0)]
    [InlineData("coppock(10,14,11)", 0)]
    [InlineData("kst(10,15,20,30,10,10,10,15,9)", 0)]
    [InlineData("bop", 0)]
    [InlineData("tr", 0)]
    [InlineData("stddev(20)", 0)]
    [InlineData("rvol(20)", 1)]
    [InlineData("linreg(20)", 0, 1)]
    [InlineData("hv(20)", 0)]
    [InlineData("eom(14)", 0)]
    [InlineData("fisher(9)", 0)]
    public void AnEntry_OverMovingThenFlatBars_ReadsItsFlatValueExactly(
        string spec,
        decimal flat,
        int line = 0
    )
    {
        var request = Request(spec);

        var values = request.Definition.Compute(ThenFlat(Bars(60), 60), request.Arguments);

        values[line][^1].Should().Be(flat);
    }

    [Theory]
    [InlineData("pivots(1)")]
    [InlineData("fibpivots(5)")]
    [InlineData("camarilla(1)")]
    public void PivotLevels_AfterAFlatWindow_AllSitAtThePrice(string spec)
    {
        var request = Request(spec);
        var bars = ThenFlat(Bars(60), 10);

        var values = request.Definition.Compute(bars, request.Arguments);

        var price = bars.Closes[^1];
        values.Should().OnlyContain(level => level[level.Count - 1] == price);
    }

    [Fact]
    public void Pivots_TheDefaultLevels_ComeFromTheSessionBefore()
    {
        // The day before: high 12, low 9, close 11, so P = 32 / 3 and R1 = 2P - 9. The day itself does not count.
        var bars = new TechnicalIndicatorInput(
            [10, 10, 30],
            [11, 12, 40],
            [9, 9, 1],
            [10, 11, 35],
            [1, 1, 1]
        );

        var values = TechnicalIndicatorCatalog.Find("pivots").Compute(bars, [1]);

        values[0][2].Should().Be(10.6667m);
        values[1][2].Should().Be(12.3333m);
        values[0][1].Should().Be(10m);
    }

    [Theory]
    [InlineData("adx")]
    [InlineData("tsi")]
    public void ARatioOfTwoAverages_OverYearsOfUnchangedCloses_HoldsWhereItSettled(string spec)
    {
        // Both averages decay alike over a flat run, so the ratio settles; in decimal they stalled a few steps above
        // zero after about a thousand quiet days and the ratio read 100.
        var request = Request(spec);

        var values = request.Definition.Compute(ThenFlat(Bars(60), 2_500), request.Arguments);

        values.Should().OnlyContain(line => line[line.Count - 1] == line[360]);
    }

    [Fact]
    public void McGinley_AOneDayCrash_StopsAtTheCloseAndKeepsMoving()
    {
        // From 100 to 40 in a day: the step would carry the line below zero, so it stops at 40; when the close moves
        // to 45 it rises by 5 / (14 × 1.125^4) = 0.2230.
        List<decimal> closes = [.. Enumerable.Repeat(100m, 30), .. Enumerable.Repeat(40m, 11), 45m];
        var bars = new TechnicalIndicatorInput(
            [.. closes],
            closes,
            closes,
            closes,
            closes.Select(_ => 1_000L).ToList()
        );

        var values = TechnicalIndicatorCatalog.Find("mcginley").Compute(bars, [14]);

        values[0][30].Should().Be(40m);
        values[0][^1].Should().Be(40.2230m);
    }

    [Theory]
    // A ratio of 10^8 raised to the fourth power overflows a decimal, and its inverse underflows to a zero divisor.
    [InlineData(1_000_000, 0.01)]
    [InlineData(0.01, 1_000_000)]
    public void McGinley_ACloseFarFromTheLine_NeitherThrowsNorPassesIt(double before, double after)
    {
        List<decimal> closes = [.. Enumerable.Repeat((decimal)before, 14), (decimal)after];
        var bars = new TechnicalIndicatorInput(
            [.. closes],
            closes,
            closes,
            closes,
            closes.Select(_ => 1_000L).ToList()
        );

        var values = TechnicalIndicatorCatalog.Find("mcginley").Compute(bars, [14]);

        values[0]
            [^1]
            .Should()
            .BeInRange(
                Math.Min((decimal)before, (decimal)after),
                Math.Max((decimal)before, (decimal)after)
            );
    }

    [Fact]
    public void VolumeOscillator_YearsWithoutVolume_ReadsMinus100()
    {
        var values = TechnicalIndicatorCatalog
            .Find("vo")
            .Compute(ThenFlat(Bars(60), 2_500, volume: 0), [5, 10]);

        values[0][^1].Should().Be(-100m);
    }

    [Fact]
    public void MassIndex_YearsWithoutARange_FallsTowardZero()
    {
        // The day's range EMA decays faster than its own EMA, so their ratio, and the sum of 25 of them, falls toward 0.
        var values = TechnicalIndicatorCatalog
            .Find("mass")
            .Compute(ThenFlat(Bars(60), 2_500), [9, 25]);

        values[0][^1].Should().BeLessThan(0.1m);
    }

    [Fact]
    public void Rsi_ALongFlatRunAfterMoves_HoldsTheLastValue()
    {
        // RSI(2)'s averages halve each flat day, so they would fall below decimal's smallest step within a hundred
        // days, not together.
        var bars = ThenFlat(Bars(30), 400);

        var values = TechnicalIndicatorCatalog.Find("rsi").Compute(bars, [2]);

        values[0].Skip(29).Should().OnlyContain(value => value == values[0][29]);
    }

    [Fact]
    public void Rsi_AJumpAfterALongFlatRun_ReadsNearTheTop()
    {
        // Ninety flat days shrink RSI(2)'s loss to a few steps above zero; the jump's gain over it would pass decimal's
        // largest value as a ratio.
        List<decimal> closes = [100m, 101m, 100m, .. Enumerable.Repeat(100m, 90), 200m];
        var bars = new TechnicalIndicatorInput(
            [.. closes],
            closes,
            closes,
            closes,
            closes.Select(_ => 1_000L).ToList()
        );

        var values = TechnicalIndicatorCatalog.Find("rsi").Compute(bars, [2]);

        values[0][^1].Should().Be(100m);
    }

    [Fact]
    public void ConnorsRsi_ALongFlatRunAfterMoves_SettlesOnOneValue()
    {
        var bars = ThenFlat(Bars(130), 400);

        var values = TechnicalIndicatorCatalog.Find("crsi").Compute(bars, [3, 2, 100]);

        values[0].TakeLast(250).Distinct().Should().ContainSingle();
    }

    [Fact]
    public void ConnorsRsi_AnEarlierChangeEqualToToday_CountsAsAtOrBelowIt()
    {
        // Closes alternate exactly ±10%, so today's +10% ties one of the three changes before it. RSI(2) of the
        // close is 66.4799 and of the streak 67.7419 (worked by hand); counting the tie ranks today at 100, not 66.67.
        List<decimal> closes = [100m, 110m, 99m, 108.9m, 98.01m, 107.811m];
        var bars = new TechnicalIndicatorInput(
            [.. closes],
            closes,
            closes,
            closes,
            closes.Select(_ => 1_000L).ToList()
        );

        var values = TechnicalIndicatorCatalog.Find("crsi").Compute(bars, [2, 2, 3]);

        values[0][^1].Should().Be(78.0739m);
    }

    [Fact]
    public void Kama_AFlatRunAfterMoves_ReachesTheClose()
    {
        // A window without any change counts as fully efficient, so KAMA moves at the fast EMA's speed onto the close.
        var bars = ThenFlat(Bars(60), 60);

        var values = TechnicalIndicatorCatalog.Find("kama").Compute(bars, [10, 2, 30]);

        values[0][^1].Should().Be(bars.Closes[^1]);
    }

    [Theory]
    [InlineData(10.01, 10, 10)]
    [InlineData(152.37, 150.12, 151)]
    public void Cci_AWindowWhoseTypicalPriceNeverMoved_HasNoValue(
        decimal high,
        decimal low,
        decimal close
    )
    {
        var values = TechnicalIndicatorCatalog
            .Find("cci")
            .Compute(Flat(40, 1_000, high, low, close), [20]);

        values[0].Should().OnlyContain(value => value == null);
    }

    [Fact]
    public void StochRsi_UnchangedClosesAfterItStarts_ReadFlatAt50()
    {
        // Thirty moving closes start RSI; forty unchanged ones leave its averages decaying together, so RSI is flat.
        var moving = Bars(30);
        var closes = moving.Closes.Concat(Enumerable.Repeat(moving.Closes[^1], 40)).ToList();
        var bars = new TechnicalIndicatorInput(
            [.. closes],
            closes,
            closes,
            closes,
            closes.Select(_ => 1_000L).ToList()
        );

        var values = TechnicalIndicatorCatalog.Find("stochrsi").Compute(bars, [14, 14, 3, 3]);

        values[0][^1].Should().Be(50m);
        values[1][^1].Should().Be(50m);
    }

    [Fact]
    public void Aroon_ATiedHigh_CountsTheMostRecentDay()
    {
        // Highs over aroon(4): the window's top, 15, is set on day 1 and matched on day 4, the day read.
        var bars = new TechnicalIndicatorInput(
            [11, 12, 14, 10, 12],
            [12, 15, 11, 13, 15],
            [10, 10, 9, 8, 7],
            [11, 14, 10, 12, 14],
            [1, 1, 1, 1, 1]
        );

        var values = TechnicalIndicatorCatalog.Find("aroon").Compute(bars, [4]);

        values[0][4].Should().Be(100m);
        values[1][4].Should().Be(100m);
    }

    // A series priced below the formulas' rounding is computed scaled up and divided back by the powers each column
    // declares, so every column must move with prices and volumes exactly as declared: here prices, then volumes, are
    // multiplied by ten and each column must follow by ten to its declared power.
    [Theory]
    [MemberData(nameof(Specs))]
    public void EveryColumn_MovesWithPricesAndVolumes_AsItDeclares(string spec)
    {
        var request = Request(spec);
        var bars = Walk(700);
        var pricier = bars with
        {
            Opens = bars.Opens.Select(value => value * 10).ToList(),
            Highs = bars.Highs.Select(value => value * 10).ToList(),
            Lows = bars.Lows.Select(value => value * 10).ToList(),
            Closes = bars.Closes.Select(value => value * 10).ToList(),
        };
        var busier = bars with { Volumes = bars.Volumes.Select(value => value * 10).ToList() };

        var values = request.Definition.Compute(bars, request.Arguments);
        var priced = request.Definition.Compute(pricier, request.Arguments);
        var traded = request.Definition.Compute(busier, request.Arguments);

        for (var line = 0; line < values.Count; line++)
        {
            var output = request.Definition.Outputs[line];
            Follows(values[line], priced[line], output.PriceScaling)
                .Should()
                .BeTrue(
                    $"{spec} {output.Key} should move with prices to the power {output.PriceScaling}"
                );
            Follows(values[line], traded[line], output.VolumeScaling)
                .Should()
                .BeTrue(
                    $"{spec} {output.Key} should move with volumes to the power {output.VolumeScaling}"
                );
        }
    }

    // A market without a market volume refuses the entries that read it, so the flag must say exactly which do.
    [Theory]
    [MemberData(nameof(Ids))]
    public void UsesVolume_IsSetExactlyWhereTheValuesReadVolume(string id)
    {
        var definition = TechnicalIndicatorCatalog.Find(id);
        var arguments = definition.Parameters.Select(parameter => parameter.Default).ToList();
        var bars = Walk(700);
        var random = new Random(7);
        var reshuffled = bars with
        {
            Volumes = bars
                .Volumes.Select(_ => 1_000_000_000L + random.Next(0, 500_000_000))
                .ToList(),
        };

        var changed = definition
            .Compute(bars, arguments)
            .Zip(definition.Compute(reshuffled, arguments))
            .Any(pair => !pair.First.SequenceEqual(pair.Second));

        changed.Should().Be(definition.UsesVolume);
    }

    // Whether `after` is `before` times ten to `power`, over every row both print, within the rounding of the
    // formulas' four decimals: a wrong power is off by a factor of ten on every row.
    private static bool Follows(
        IReadOnlyList<decimal?> before,
        IReadOnlyList<decimal?> after,
        int power
    )
    {
        var factor = power >= 0 ? Ten(power) : 1m / Ten(-power);
        var rows = before
            .Zip(after)
            .Where(pair => pair.First is not null && pair.Second is not null)
            .Select(pair => (Expected: pair.First!.Value * factor, Actual: pair.Second!.Value))
            .ToList();
        if (rows.Count == 0)
            return before.SequenceEqual(after);
        var off = rows.Sum(row => Math.Abs(row.Actual - row.Expected));
        var size = rows.Sum(row => Math.Abs(row.Actual));
        return off <= 0.001m * size + 0.001m * rows.Count;
    }

    private static TechnicalIndicatorRequest Request(string spec)
    {
        var (requests, error) = TechnicalIndicatorParser.Parse(spec);
        error.Should().BeNull();
        return requests.Single();
    }

    private static decimal Ten(int power) =>
        Enumerable.Repeat(10m, power).Aggregate(1m, (x, y) => x * y);

    // Two waves over a slow rise, so trends turn often and every range is open.
    private static TechnicalIndicatorInput Bars(int count)
    {
        var closes = Enumerable
            .Range(0, count)
            .Select(i =>
                Math.Round(100 + 10 * Math.Sin(i / 7.0) + 5 * Math.Sin(i / 3.1) + i * 0.05, 2)
            )
            .ToList();
        return new TechnicalIndicatorInput(
            closes.Select((close, i) => (decimal?)(i == 0 ? close : closes[i - 1])).ToList(),
            closes
                .Select((close, i) => (decimal)Math.Round(close + 1 + Math.Abs(Math.Sin(i)), 2))
                .ToList(),
            closes
                .Select((close, i) => (decimal)Math.Round(close - 1 - Math.Abs(Math.Cos(i)), 2))
                .ToList(),
            closes.Select(close => (decimal)close).ToList(),
            Enumerable.Range(0, count).Select(i => 1_000_000L + i % 17 * 10_000L).ToList()
        );
    }

    private static TechnicalIndicatorInput Flat(
        int count,
        long volume,
        decimal high = 10m,
        decimal low = 10m,
        decimal close = 10m
    ) =>
        new(
            Enumerable.Repeat<decimal?>(close, count).ToList(),
            Enumerable.Repeat(high, count).ToList(),
            Enumerable.Repeat(low, count).ToList(),
            Enumerable.Repeat(close, count).ToList(),
            Enumerable.Repeat(volume, count).ToList()
        );

    // A seeded random walk, 2% a day around $1,000 on a billion shares a day: wide swings and large running totals,
    // where a seed that has not faded shows most.
    private static TechnicalIndicatorInput Walk(int count)
    {
        var random = new Random(20261130);
        var closes = new List<decimal>();
        var close = 1000.0;
        for (var i = 0; i < count; i++)
        {
            var normal =
                Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()))
                * Math.Cos(2 * Math.PI * random.NextDouble());
            close *= 1 + 0.02 * normal;
            closes.Add(Math.Round((decimal)close, 2));
        }
        var opens = closes.Select((value, i) => i == 0 ? value : closes[i - 1]).ToList();
        return new TechnicalIndicatorInput(
            [.. opens],
            closes.Select((value, i) => Math.Round(Math.Max(value, opens[i]) * 1.005m, 2)).ToList(),
            closes.Select((value, i) => Math.Round(Math.Min(value, opens[i]) * 0.995m, 2)).ToList(),
            closes,
            closes.Select(_ => 1_000_000_000L + random.Next(0, 500_000_000)).ToList()
        );
    }

    // The bars, then `count` sessions that open, trade and close at the last close, each on `volume` shares.
    private static TechnicalIndicatorInput ThenFlat(
        TechnicalIndicatorInput bars,
        int count,
        long volume = 1_000_000
    )
    {
        var last = bars.Closes[^1];
        List<decimal> Extend(List<decimal> values) =>
            [.. values, .. Enumerable.Repeat(last, count)];
        return new(
            [.. bars.Opens, .. Enumerable.Repeat<decimal?>(last, count)],
            Extend(bars.Highs),
            Extend(bars.Lows),
            Extend(bars.Closes),
            [.. bars.Volumes, .. Enumerable.Repeat(volume, count)]
        );
    }

    private static TechnicalIndicatorInput Tail(TechnicalIndicatorInput bars, int count)
    {
        List<T> Last<T>(List<T> values) => values.Skip(values.Count - count).ToList();
        return new(
            Last(bars.Opens),
            Last(bars.Highs),
            Last(bars.Lows),
            Last(bars.Closes),
            Last(bars.Volumes)
        );
    }

    private static TechnicalIndicatorInput WithoutVolume(TechnicalIndicatorInput bars) =>
        bars with
        {
            Volumes = bars.Volumes.Select(_ => 0L).ToList(),
        };
}
