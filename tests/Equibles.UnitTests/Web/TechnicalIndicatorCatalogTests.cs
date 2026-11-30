using Equibles.Yahoo.Repositories.Technicals;

namespace Equibles.UnitTests.Web;

// What every catalogue entry promises the calculator: its first value lands exactly where its warm-up says, a windowed
// value reads nothing older than its ReadsBack, and no input shape throws. The calculator and the split cut rely on
// all three, so a new entry is checked here without a test of its own.
public class TechnicalIndicatorCatalogTests
{
    public static TheoryData<string> Ids =>
        new(TechnicalIndicatorCatalog.All.Select(entry => entry.Id));

    [Theory]
    [MemberData(nameof(Ids))]
    public void AnEntryAtItsDefaults_HasEveryValueOnceItsWarmupFits(string id)
    {
        var request = Defaults(id);
        var bars = Bars(request.WarmupBars + 1);

        var values = request.Definition.Compute(bars, request.Arguments);

        values
            .Should()
            .OnlyContain(
                line => line[line.Count - 1] != null,
                $"{id} warms up in {request.WarmupBars} bars"
            );
        if (request.ReadsBack != null && request.WarmupBars > 0)
        {
            var shorter = request.Definition.Compute(Bars(request.WarmupBars), request.Arguments);
            shorter
                .Should()
                .Contain(
                    line => line[line.Count - 1] == null,
                    $"{id} needs all {request.WarmupBars + 1} bars"
                );
        }
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void AWindowedEntry_ReadsNothingOlderThanItsReadsBack(string id)
    {
        var request = Defaults(id);
        if (request.ReadsBack is not { } readsBack)
            return;
        var bars = Bars(readsBack + 20);
        var older = new TechnicalIndicatorInput(
            bars.Highs.Select((high, i) => i < 20 ? high * 3 : high).ToList(),
            bars.Lows.Select((low, i) => i < 20 ? low / 3 : low).ToList(),
            bars.Closes.Select((close, i) => i < 20 ? close * 2 : close).ToList(),
            bars.Volumes.Select((volume, i) => i < 20 ? volume * 5 : volume).ToList()
        );

        var values = request.Definition.Compute(bars, request.Arguments);
        var changed = request.Definition.Compute(older, request.Arguments);

        changed.Select(line => line[^1]).Should().Equal(values.Select(line => line[^1]));
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void AnyInput_GivesOneValueListPerOutputAsLongAsTheBars(string id)
    {
        var request = Defaults(id);
        var inputs = new[] { 0, 1, 2, 5 }
            .Select(Bars)
            .Append(Flat(300, volume: 1_000))
            .Append(Flat(300, volume: 0))
            // Typical prices whose third repeats in decimal: (10.01 + 10 + 10) / 3 and (152.37 + 150.12 + 151) / 3.
            .Append(Flat(300, 1_000, high: 10.01m, low: 10m, close: 10m))
            .Append(Flat(300, 1_000, high: 152.37m, low: 150.12m, close: 151m))
            .Append(WithoutVolume(Bars(300)));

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
            [12, 15, 11, 13, 15],
            [10, 10, 9, 8, 7],
            [11, 14, 10, 12, 14],
            [1, 1, 1, 1, 1]
        );

        var values = TechnicalIndicatorCatalog.Find("aroon").Compute(bars, [4]);

        values[0][4].Should().Be(100m);
        values[1][4].Should().Be(100m);
    }

    private static TechnicalIndicatorRequest Defaults(string id)
    {
        var definition = TechnicalIndicatorCatalog.Find(id);
        return new TechnicalIndicatorRequest(
            definition,
            definition.Parameters.Select(parameter => parameter.Default).ToList()
        );
    }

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
            Enumerable.Repeat(high, count).ToList(),
            Enumerable.Repeat(low, count).ToList(),
            Enumerable.Repeat(close, count).ToList(),
            Enumerable.Repeat(volume, count).ToList()
        );

    private static TechnicalIndicatorInput WithoutVolume(TechnicalIndicatorInput bars) =>
        bars with
        {
            Volumes = bars.Volumes.Select(_ => 0L).ToList(),
        };
}
