using Equibles.Yahoo.Repositories.Technicals.Formulas;
using static Equibles.Yahoo.Repositories.Technicals.Catalog.CatalogArguments;

namespace Equibles.Yahoo.Repositories.Technicals.Catalog;

internal static class TrendIndicators
{
    private static readonly IReadOnlyList<decimal> TrendLine = [25m];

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
            Id = "wma",
            Name = "Weighted moving average",
            ShortName = "WMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "An average of the close weighted 1 to n toward the latest day, so it turns sooner than the SMA.",
            Aliases = ["weightedmovingaverage", "lwma"],
            Parameters = [Period(20, 400)],
            Outputs = [new("value", "WMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) => [MovingAverageFormulas.Wma(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "hma",
            Name = "Hull moving average",
            ShortName = "HMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "Alan Hull's average, which tracks the close with little lag; its slope reads as the trend.",
            Aliases = ["hull", "hullma", "hullmovingaverage"],
            Parameters = [Period(9, 400)],
            Outputs = [new("value", "HMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = args => HullReadsBack(args) - 1,
            ReadsBack = args => HullReadsBack(args),
            Compute = (bars, args) => [MovingAverageFormulas.Hma(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "vwma",
            Name = "Volume-weighted moving average",
            ShortName = "VWMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "The average close weighted by each day's volume; above the SMA when heavy days closed higher.",
            Aliases = ["volumeweightedmovingaverage"],
            Parameters = [Period(20, 400)],
            Outputs = [new("value", "VWMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) => [MovingAverageFormulas.Vwma(bars, Whole(args[0]))],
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
            Id = "adx",
            Name = "Average directional index (ADX)",
            ShortName = "ADX",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "ADX scores trend strength from 0 to 100, above 25 reads as trending; +DI above -DI reads as an uptrend.",
            Aliases =
            [
                "dmi",
                "averagedirectionalindex",
                "directionalmovement",
                "directionalmovementindex",
            ],
            Parameters = [Period(14, 100)],
            Outputs =
            [
                // The 25 trend line sits on every column, since a pane takes its guide lines from its first one.
                new("plusDi", "+DI", TechnicalIndicatorUnit.Index, 2, ReferenceLevels: TrendLine),
                new("minusDi", "-DI", TechnicalIndicatorUnit.Index, 2, ReferenceLevels: TrendLine),
                new("adx", "ADX", TechnicalIndicatorUnit.Index, 2, ReferenceLevels: TrendLine),
            ],
            // Recursive (Wilder, twice): ten periods leave the seeds' weight near a hundred-thousandth.
            WarmupBars = args => Whole(args[0]) * 10,
            ReadsBack = _ => null,
            Compute = (bars, args) => DirectionalFormulas.Adx(bars, Whole(args[0])),
        },
        new()
        {
            Id = "aroon",
            Name = "Aroon",
            ShortName = "Aroon",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "Up and Down score how recently the period's high and low were set, 0 to 100; Up above 70 with Down below 30 reads as an uptrend.",
            Aliases = ["aroonindicator", "aroonoscillator"],
            Parameters = [Period(14, 400)],
            Outputs =
            [
                new(
                    "up",
                    "Up",
                    TechnicalIndicatorUnit.Index,
                    2,
                    ReferenceLevels: Oversold30Overbought70
                ),
                new("down", "Down", TechnicalIndicatorUnit.Index, 2),
                new(
                    "oscillator",
                    "Oscillator",
                    TechnicalIndicatorUnit.Ratio,
                    2,
                    Plot: TechnicalIndicatorPlot.TableOnly
                ),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => DirectionalFormulas.Aroon(bars, Whole(args[0])),
        },
        new()
        {
            Id = "ichimoku",
            Name = "Ichimoku Cloud",
            ShortName = "Ichimoku",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "A close above the cloud between Span A and Span B reads as an uptrend; the conversion line crossing above the base line as rising momentum.",
            Aliases = ["ichimokucloud", "ichimokukinkohyo"],
            Parameters =
            [
                new("conversionPeriod", "Days in the conversion line's high-low range.", 9, 2, 100),
                new("basePeriod", "Days in the base line's high-low range.", 26, 2, 200),
                new("spanBPeriod", "Days in Span B's high-low range.", 52, 2, 400),
                new(
                    "displacement",
                    "Sessions the spans are drawn ahead, counting the day itself, so 26 draws them 25 sessions later.",
                    26,
                    1,
                    100
                ),
            ],
            Outputs =
            [
                new("conversion", "Conversion", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("base", "Base", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("spanA", "Span A", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("spanB", "Span B", TechnicalIndicatorUnit.Price, null, Overlay: true),
            ],
            WarmupBars = args => IchimokuReadsBack(args) - 1,
            ReadsBack = args => IchimokuReadsBack(args),
            Compute = (bars, args) =>
                IchimokuFormula.Compute(
                    bars,
                    Whole(args[0]),
                    Whole(args[1]),
                    Whole(args[2]),
                    Whole(args[3])
                ),
        },
        new()
        {
            Id = "psar",
            Name = "Parabolic SAR",
            ShortName = "SAR",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "A trailing stop below the price in an uptrend and above it in a downtrend; the price crossing it turns the trend.",
            Aliases = ["sar", "parabolic", "parabolicsar"],
            Parameters =
            [
                new(
                    "start",
                    "Acceleration factor at the start of each trend.",
                    0.02m,
                    0.001m,
                    1,
                    WholeNumber: false
                ),
                new(
                    "increment",
                    "Added to the factor with each new extreme.",
                    0.02m,
                    0.001m,
                    1,
                    WholeNumber: false
                ),
                new(
                    "maximum",
                    "The most the factor grows to.",
                    0.2m,
                    0.001m,
                    1,
                    WholeNumber: false
                ),
            ],
            Outputs = [new("value", "SAR", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = _ => PathWarmupBars,
            ReadsBack = _ => null,
            Validate = args =>
                args[0] <= args[2] && args[1] <= args[2]
                    ? null
                    : "psar start and increment must not exceed maximum.",
            Compute = (bars, args) =>
                [TrailingStopFormulas.ParabolicSar(bars, args[0], args[1], args[2])],
        },
        new()
        {
            Id = "supertrend",
            Name = "Supertrend",
            ShortName = "Supertrend",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "A trailing line below the price in an uptrend and above it in a downtrend; a close through it turns the trend.",
            Parameters =
            [
                new("period", "Days in the ATR.", 10, 2, 200),
                new(
                    "multiplier",
                    "ATRs between the day's midpoint and each band.",
                    3,
                    0.1m,
                    20,
                    WholeNumber: false
                ),
            ],
            Outputs =
            [
                new("value", "Supertrend", TechnicalIndicatorUnit.Price, null, Overlay: true),
            ],
            WarmupBars = args => Math.Max(PathWarmupBars, Whole(args[0]) * 10),
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                [TrailingStopFormulas.Supertrend(bars, Whole(args[0]), args[1])],
        },
    ];

    private static int HullReadsBack(IReadOnlyList<decimal> args) =>
        Whole(args[0]) + MovingAverageFormulas.HullRoot(Whole(args[0])) - 1;

    // Span B's window, drawn displacement − 1 sessions later, is the furthest any line reads.
    private static int IchimokuReadsBack(IReadOnlyList<decimal> args) =>
        Math.Max(Whole(args[0]), Math.Max(Whole(args[1]), Whole(args[2]))) + Whole(args[3]) - 1;
}
