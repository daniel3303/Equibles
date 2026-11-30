namespace Equibles.Yahoo.Repositories.Technicals;

// Every indicator the platform serves, in the order catalogue listings show them. The maths stays in
// TechnicalIndicatorService; an entry only says how to call it, how far it reads back and what it prints.
public static class TechnicalIndicatorCatalog
{
    // The most bars any entry may read before a range; bounds one request's price read.
    public const int MaxWarmupBars = 2000;

    private static readonly IReadOnlyList<decimal> Oversold30Overbought70 = [70m, 30m];
    private static readonly IReadOnlyList<decimal> Oversold20Overbought80 = [80m, 20m];

    public static IReadOnlyList<TechnicalIndicatorDefinition> All { get; } =
    [
        new()
        {
            Id = "sma",
            Name = "Simple moving average",
            ShortName = "SMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading = "The average close over the period; price above it reads as an uptrend.",
            Aliases = ["ma", "simplemovingaverage"],
            Parameters = [Period(20, 400)],
            Outputs = [new("value", "SMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) =>
                [TechnicalIndicatorService.ComputeSma(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "ema",
            Name = "Exponential moving average",
            ShortName = "EMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "An average of the close that weights recent days more, so it turns sooner than the SMA.",
            Aliases = ["exponentialmovingaverage"],
            Parameters = [Period(20, 400)],
            Outputs = [new("value", "EMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            // Recursive: five periods leave the seed's weight below a thousandth.
            WarmupBars = args => Whole(args[0]) * 5,
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                [TechnicalIndicatorService.ComputeEma(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "macd",
            Name = "Moving average convergence divergence (MACD)",
            ShortName = "MACD",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "The fast EMA minus the slow EMA; the line crossing above its signal reads as rising momentum.",
            Aliases = ["movingaverageconvergencedivergence"],
            Parameters =
            [
                new("fastPeriod", "Days in the fast EMA.", 12, 2, 100),
                new("slowPeriod", "Days in the slow EMA.", 26, 3, 200),
                new("signalPeriod", "Days in the signal line's EMA of the MACD line.", 9, 2, 100),
            ],
            Outputs =
            [
                new("line", "Line", TechnicalIndicatorUnit.Price, 4),
                new("signal", "Signal", TechnicalIndicatorUnit.Price, 4),
                new(
                    "histogram",
                    "Histogram",
                    TechnicalIndicatorUnit.Price,
                    4,
                    Plot: TechnicalIndicatorPlot.Histogram
                ),
            ],
            WarmupBars = args => (Whole(args[1]) + Whole(args[2])) * 5,
            ReadsBack = _ => null,
            Validate = args =>
                args[0] < args[1] ? null : "macd fastPeriod must be below slowPeriod.",
            Compute = (bars, args) =>
            {
                var (line, signal, histogram) = TechnicalIndicatorService.ComputeMacd(
                    bars.Closes,
                    Whole(args[0]),
                    Whole(args[1]),
                    Whole(args[2])
                );
                return [line, signal, histogram];
            },
        },
        new()
        {
            Id = "rsi",
            Name = "Relative strength index (RSI)",
            ShortName = "RSI",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "Wilder's 0 to 100 momentum gauge; above 70 reads overbought, below 30 oversold.",
            Aliases = ["relativestrengthindex"],
            Parameters = [Period(14, 100)],
            Outputs =
            [
                new(
                    "value",
                    "RSI",
                    TechnicalIndicatorUnit.Index,
                    2,
                    ReferenceLevels: Oversold30Overbought70
                ),
            ],
            // Recursive (Wilder): ten periods leave the seed's weight near a hundred-thousandth.
            WarmupBars = args => Whole(args[0]) * 10,
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                [TechnicalIndicatorService.ComputeRsi(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "stoch",
            Name = "Stochastic oscillator",
            ShortName = "Stoch",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "Where the close sits in its high-low range, 0 to 100; above 80 reads overbought, below 20 oversold.",
            Aliases = ["stochastic", "stochasticoscillator"],
            Parameters =
            [
                new("kPeriod", "Days in the high-low range of %K.", 14, 2, 100),
                new("dPeriod", "Days averaged into %D, the signal line.", 3, 1, 50),
            ],
            Outputs =
            [
                new(
                    "k",
                    "%K",
                    TechnicalIndicatorUnit.Index,
                    2,
                    ReferenceLevels: Oversold20Overbought80
                ),
                new(
                    "d",
                    "%D",
                    TechnicalIndicatorUnit.Index,
                    2,
                    ReferenceLevels: Oversold20Overbought80
                ),
            ],
            WarmupBars = args => Whole(args[0]) + Whole(args[1]) - 2,
            ReadsBack = args => Whole(args[0]) + Whole(args[1]) - 1,
            Compute = (bars, args) =>
            {
                var (k, d) = TechnicalIndicatorService.ComputeStochastic(
                    bars.Highs,
                    bars.Lows,
                    bars.Closes,
                    Whole(args[0]),
                    Whole(args[1])
                );
                return [k, d];
            },
        },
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
            Id = "atr",
            Name = "Average true range (ATR)",
            ShortName = "ATR",
            Family = TechnicalIndicatorFamily.Volatility,
            Reading =
                "Wilder's average daily range including gaps, in price units; used for position sizing and stops.",
            Aliases = ["averagetruerange"],
            Parameters = [Period(14, 200)],
            Outputs = [new("value", "ATR", TechnicalIndicatorUnit.Price, 4)],
            // Two periods, as the indicator has always warmed up; its values do not change with this release.
            WarmupBars = args => Whole(args[0]) * 2,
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
            Id = "obv",
            Name = "On-balance volume (OBV)",
            ShortName = "OBV",
            Family = TechnicalIndicatorFamily.Volume,
            Reading =
                "A running total adding the day's volume on up closes and subtracting it on down closes; read its slope, not its level.",
            Aliases = ["onbalancevolume"],
            Outputs = [new("value", "OBV", TechnicalIndicatorUnit.Shares, 0)],
            Anchored = true,
            WarmupBars = _ => 0,
            ReadsBack = _ => null,
            Compute = (bars, _) =>
                [
                    TechnicalIndicatorService
                        .ComputeObv(bars.Closes, bars.Volumes)
                        .Select(value => (decimal?)value)
                        .ToList(),
                ],
        },
    ];

    private static readonly Dictionary<string, TechnicalIndicatorDefinition> ByName =
        All.SelectMany(definition =>
                definition
                    .Aliases.Append(definition.Id)
                    .Select(name => (Name: Normalize(name), Definition: definition))
            )
            .ToDictionary(entry => entry.Name, entry => entry.Definition);

    // An id or alias, ignoring case, spaces, dashes and underscores (Bollinger_Bands, bollinger-bands).
    public static TechnicalIndicatorDefinition Find(string name) =>
        name == null ? null : ByName.GetValueOrDefault(Normalize(name));

    public static string Ids => string.Join(", ", All.Select(definition => definition.Id));

    internal static string Normalize(string name) =>
        new string(
            name.Where(character => character is not (' ' or '-' or '_')).ToArray()
        ).ToLowerInvariant();

    private static TechnicalIndicatorParameter Period(decimal defaultValue, decimal max) =>
        new("period", "Days in the window.", defaultValue, 2, max);

    private static int Whole(decimal value) => (int)value;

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
