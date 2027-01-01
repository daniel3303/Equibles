using Equibles.Prices.Repositories.Technicals.Formulas;
using static Equibles.Prices.Repositories.Technicals.Catalog.CatalogArguments;

namespace Equibles.Prices.Repositories.Technicals.Catalog;

internal static class VolatilityIndicators
{
    public static IReadOnlyList<TechnicalIndicatorDefinition> All { get; } =
    [
        new()
        {
            Id = "bbands",
            Name = "Bollinger Bands",
            ShortName = "BB",
            Family = TechnicalIndicatorFamily.Volatility,
            Reading =
                "Bands a set number of standard deviations around the SMA; %B above 1 or below 0 is a close outside them.",
            Aliases = ["bollinger", "bollingerbands", "bb"],
            Parameters =
            [
                Period(20, 400),
                new(
                    "stdDev",
                    "Standard deviations between the middle band and each outer band.",
                    2,
                    0.1m,
                    10,
                    WholeNumber: false
                ),
            ],
            Outputs =
            [
                new(
                    "lower",
                    "Lower",
                    TechnicalIndicatorUnit.Price,
                    null,
                    Overlay: true,
                    Plot: TechnicalIndicatorPlot.BandLower
                ),
                new("middle", "Middle", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new(
                    "upper",
                    "Upper",
                    TechnicalIndicatorUnit.Price,
                    null,
                    Overlay: true,
                    Plot: TechnicalIndicatorPlot.BandUpper
                ),
                new(
                    "percentB",
                    "%B",
                    TechnicalIndicatorUnit.Ratio,
                    2,
                    Plot: TechnicalIndicatorPlot.TableOnly
                ),
                new(
                    "bandwidth",
                    "Bandwidth",
                    TechnicalIndicatorUnit.Ratio,
                    4,
                    Plot: TechnicalIndicatorPlot.TableOnly
                ),
            ],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) =>
            {
                var (middle, upper, lower) = TechnicalIndicatorService.ComputeBollingerBands(
                    bars.Closes,
                    Whole(args[0]),
                    args[1]
                );
                var percentB = bars
                    .Closes.Select((close, i) => PercentB(close, upper[i], lower[i]))
                    .ToList();
                var bandwidth = middle
                    .Select((mid, i) => Bandwidth(mid, upper[i], lower[i]))
                    .ToList();
                return [lower, middle, upper, percentB, bandwidth];
            },
        },
        new()
        {
            Id = "keltner",
            Name = "Keltner Channels",
            ShortName = "KC",
            Family = TechnicalIndicatorFamily.Volatility,
            UsesRange = true,
            Reading =
                "Bands a set number of ATRs around the EMA of the close; a close outside them reads as a strong move.",
            Aliases = ["kc", "keltnerchannel", "keltnerchannels"],
            Parameters =
            [
                Period(20, 400),
                new(
                    "multiplier",
                    "ATRs between the middle line and each band.",
                    2,
                    0.1m,
                    10,
                    WholeNumber: false
                ),
                new("atrPeriod", "Days in the ATR.", 10, 2, 200),
            ],
            Outputs =
            [
                new(
                    "lower",
                    "Lower",
                    TechnicalIndicatorUnit.Price,
                    null,
                    Overlay: true,
                    Plot: TechnicalIndicatorPlot.BandLower
                ),
                new("middle", "Middle", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new(
                    "upper",
                    "Upper",
                    TechnicalIndicatorUnit.Price,
                    null,
                    Overlay: true,
                    Plot: TechnicalIndicatorPlot.BandUpper
                ),
            ],
            // Recursive: the EMA's five periods, and ten for the ATR so its seed fades.
            WarmupBars = args => Math.Max(Whole(args[0]) * 5, Whole(args[2]) * 10),
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                ChannelFormulas.Keltner(bars, Whole(args[0]), args[1], Whole(args[2])),
        },
        new()
        {
            Id = "donchian",
            Name = "Donchian Channels",
            ShortName = "DC",
            Family = TechnicalIndicatorFamily.Volatility,
            UsesRange = true,
            Reading =
                "The period's highest high and lowest low with their midpoint; a close at a new high or low reads as a breakout.",
            Aliases = ["dc", "donchianchannel", "donchianchannels"],
            Parameters = [Period(20, 400)],
            Outputs =
            [
                new(
                    "lower",
                    "Lower",
                    TechnicalIndicatorUnit.Price,
                    null,
                    Overlay: true,
                    Plot: TechnicalIndicatorPlot.BandLower
                ),
                new("middle", "Middle", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new(
                    "upper",
                    "Upper",
                    TechnicalIndicatorUnit.Price,
                    null,
                    Overlay: true,
                    Plot: TechnicalIndicatorPlot.BandUpper
                ),
            ],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) => ChannelFormulas.Donchian(bars, Whole(args[0])),
        },
        new()
        {
            Id = "envelopes",
            Name = "Moving average envelopes",
            ShortName = "Env",
            Family = TechnicalIndicatorFamily.Volatility,
            Reading =
                "Bands a fixed percent above and below the simple average of the close; a close outside them reads as stretched.",
            Aliases = ["envelope", "maenvelopes", "movingaverageenvelopes"],
            Parameters =
            [
                Period(20, 400),
                new(
                    "percent",
                    "Percent between the average and each band.",
                    2.5m,
                    0.1m,
                    50,
                    WholeNumber: false
                ),
            ],
            Outputs =
            [
                new(
                    "lower",
                    "Lower",
                    TechnicalIndicatorUnit.Price,
                    null,
                    Overlay: true,
                    Plot: TechnicalIndicatorPlot.BandLower
                ),
                new("middle", "Middle", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new(
                    "upper",
                    "Upper",
                    TechnicalIndicatorUnit.Price,
                    null,
                    Overlay: true,
                    Plot: TechnicalIndicatorPlot.BandUpper
                ),
            ],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) =>
                ChannelFormulas.Envelopes(bars.Closes, Whole(args[0]), args[1]),
        },
        new()
        {
            Id = "atr",
            Name = "Average true range (ATR)",
            ShortName = "ATR",
            Family = TechnicalIndicatorFamily.Volatility,
            UsesRange = true,
            Reading =
                "Wilder's average daily range including gaps, in price units; used for position sizing and stops.",
            Aliases = ["averagetruerange"],
            Parameters = [Period(14, 200)],
            Outputs = [new("value", "ATR", TechnicalIndicatorUnit.Price, 4)],
            // Recursive (Wilder): twenty periods, as RSI. Two, the old tool's rule, left the first rows moving with
            // startDate.
            WarmupBars = args =>
                Math.Min(TechnicalIndicatorCatalog.MaxWarmupBars, Whole(args[0]) * 20),
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                [
                    TechnicalIndicatorService.ComputeAtr(
                        bars.Highs,
                        bars.Lows,
                        bars.Closes,
                        Whole(args[0])
                    ),
                ],
        },
        new()
        {
            Id = "natr",
            Name = "Normalized average true range (NATR)",
            ShortName = "NATR",
            Family = TechnicalIndicatorFamily.Volatility,
            UsesRange = true,
            Reading =
                "ATR as a percent of the close, so volatility compares across stocks at any price.",
            Aliases = ["atrp", "atrpercent", "normalizedatr", "normalizedaveragetruerange"],
            Parameters = [Period(14, 200)],
            Outputs = [new("value", "NATR", TechnicalIndicatorUnit.Ratio, 2)],
            // ATR's own warm-up, so the two agree in one table.
            WarmupBars = args =>
                Math.Min(TechnicalIndicatorCatalog.MaxWarmupBars, Whole(args[0]) * 20),
            ReadsBack = _ => null,
            Compute = (bars, args) => [VolatilityFormulas.NormalizedAtr(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "tr",
            Name = "True range",
            ShortName = "TR",
            Family = TechnicalIndicatorFamily.Volatility,
            UsesRange = true,
            Reading =
                "The day's high-low range widened to any gap from the previous close, in price units; ATR averages it.",
            Aliases = ["trange", "truerange"],
            Outputs = [new("value", "TR", TechnicalIndicatorUnit.Price, 4)],
            WarmupBars = _ => 1,
            ReadsBack = _ => 2,
            Compute = (bars, _) => [VolatilityFormulas.TrueRange(bars)],
        },
        new()
        {
            Id = "stddev",
            Name = "Standard deviation",
            ShortName = "StdDev",
            Family = TechnicalIndicatorFamily.Volatility,
            Reading =
                "How far the close strays from its average over the period, in price units; Bollinger Bands sit a set number of these from the SMA.",
            Aliases = ["sd", "stdev", "standarddeviation"],
            Parameters = [Period(20, 400)],
            Outputs = [new("value", "StdDev", TechnicalIndicatorUnit.Price, 4)],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) =>
                [VolatilityFormulas.StandardDeviation(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "hv",
            Name = "Historical volatility",
            ShortName = "HV",
            Family = TechnicalIndicatorFamily.Volatility,
            Reading =
                "The annualised standard deviation of daily log returns over the period, in percent (252 sessions a year for stocks, 365 for a market that trades every day); compare it with implied volatility or its own history.",
            Aliases = ["historicalvolatility", "realizedvolatility", "realisedvolatility", "hvol"],
            Parameters = [Period(20, 400)],
            Outputs = [new("value", "HV", TechnicalIndicatorUnit.Ratio, 2)],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) =>
                [
                    VolatilityFormulas.HistoricalVolatility(
                        bars.Closes,
                        Whole(args[0]),
                        bars.SessionsPerYear
                    ),
                ],
        },
        new()
        {
            Id = "chop",
            Name = "Choppiness index",
            ShortName = "CHOP",
            Family = TechnicalIndicatorFamily.Volatility,
            UsesRange = true,
            Reading =
                "How sideways the market has been, 0 to 100; above 61.8 reads as choppy, below 38.2 as trending. A previous close outside its day's traded range counts as at the nearer end.",
            Aliases = ["choppiness", "choppinessindex", "ci"],
            Parameters = [Period(14, 400)],
            Outputs =
            [
                new(
                    "value",
                    "CHOP",
                    TechnicalIndicatorUnit.Index,
                    2,
                    ReferenceLevels: [61.8m, 38.2m]
                ),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => [VolatilityFormulas.Choppiness(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "mass",
            Name = "Mass index",
            ShortName = "Mass",
            Family = TechnicalIndicatorFamily.Volatility,
            UsesRange = true,
            Reading =
                "The widening of the daily range, summed; a rise above 27 then a fall below 26.5 (the reversal bulge) reads as a trend about to turn.",
            Aliases = ["massindex"],
            Parameters =
            [
                new("emaPeriod", "Days in each EMA of the range.", 9, 2, 50),
                new("sumPeriod", "Days summed.", 25, 2, 100),
            ],
            Outputs =
            [
                new(
                    "value",
                    "Mass",
                    TechnicalIndicatorUnit.Ratio,
                    2,
                    ReferenceLevels: [27m, 26.5m]
                ),
            ],
            // Recursive: two EMAs in a chain, ten periods each, then the sum's window.
            WarmupBars = args => Whole(args[0]) * 20 + Whole(args[1]),
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                [VolatilityFormulas.MassIndex(bars, Whole(args[0]), Whole(args[1]))],
        },
    ];

    // %B = (close - lower) / (upper - lower). Null while the bands fill or when they collapse to one price.
    private static decimal? PercentB(decimal close, decimal? upper, decimal? lower)
    {
        if (upper == null || lower == null || upper == lower)
            return null;
        return Math.Round((close - lower.Value) / (upper.Value - lower.Value), 4);
    }

    // Bandwidth = (upper - lower) / middle. Null while the bands fill.
    private static decimal? Bandwidth(decimal? middle, decimal? upper, decimal? lower)
    {
        if (middle == null || middle.Value == 0 || upper == null || lower == null)
            return null;
        return Math.Round((upper.Value - lower.Value) / middle.Value, 4);
    }
}
