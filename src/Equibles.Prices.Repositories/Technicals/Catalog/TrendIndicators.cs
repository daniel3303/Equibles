using Equibles.Prices.Repositories.Technicals.Formulas;
using static Equibles.Prices.Repositories.Technicals.Catalog.CatalogArguments;

namespace Equibles.Prices.Repositories.Technicals.Catalog;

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
            UsesVolume = true,
            Parameters = [Period(20, 400)],
            Outputs = [new("value", "VWMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) => [MovingAverageFormulas.Vwma(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "dema",
            Name = "Double exponential moving average (DEMA)",
            ShortName = "DEMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "Twice the EMA minus the EMA of that EMA, which follows the close with less lag than the EMA.",
            Aliases = ["doubleema", "doubleexponentialmovingaverage"],
            Parameters = [Period(20, 200)],
            Outputs = [new("value", "DEMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            // Recursive: two EMAs in a chain, each five periods past its seed.
            WarmupBars = args => Whole(args[0]) * 10,
            ReadsBack = _ => null,
            Compute = (bars, args) => [MovingAverageFormulas.Dema(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "tema",
            Name = "Triple exponential moving average (TEMA)",
            ShortName = "TEMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "Three EMAs in a chain combined to cancel most of their lag, so it turns with the close.",
            Aliases = ["tripleema", "tripleexponentialmovingaverage"],
            Parameters = [Period(20, 130)],
            Outputs = [new("value", "TEMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = args => Whole(args[0]) * 15,
            ReadsBack = _ => null,
            Compute = (bars, args) => [MovingAverageFormulas.Tema(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "trima",
            Name = "Triangular moving average (TRIMA)",
            ShortName = "TRIMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "A simple average of simple averages, weighted toward the middle of the window, so it is smoother and slower than the SMA.",
            Aliases = ["tma", "triangular", "triangularmovingaverage"],
            Parameters = [Period(20, 400)],
            Outputs = [new("value", "TRIMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) => [MovingAverageFormulas.Trima(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "kama",
            Name = "Kaufman adaptive moving average (KAMA)",
            ShortName = "KAMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "An average that speeds up when the price trends cleanly and slows down in choppy trading; a flat KAMA reads as noise.",
            Aliases = ["kaufman", "kaufmanadaptivemovingaverage"],
            Parameters =
            [
                new("period", "Days in the efficiency ratio.", 10, 2, 50),
                // The constant is squared, so a slow fast speed leaves it near the slow one even in a clean trend and its
                // start never fades within any warm-up; past 3 the first rows moved with the start date.
                new("fastPeriod", "The EMA period it moves at in a clean trend.", 2, 1, 3),
                new("slowPeriod", "The EMA period it moves at in noise.", 30, 2, 100),
            ],
            Outputs = [new("value", "KAMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            // Recursive at a speed the market sets: in noise it moves near the slow EMA's speed squared, and a longer
            // efficiency window reads noisy prices as less efficient, so it gets ten slow periods and forty windows.
            WarmupBars = args =>
                Math.Max(PathWarmupBars, Math.Max(Whole(args[2]) * 10, Whole(args[0]) * 40)),
            ReadsBack = _ => null,
            Validate = args =>
                args[1] < args[2] ? null : "kama fastPeriod must be below slowPeriod.",
            Compute = (bars, args) =>
                [
                    MovingAverageFormulas.Kama(
                        bars.Closes,
                        Whole(args[0]),
                        Whole(args[1]),
                        Whole(args[2])
                    ),
                ],
        },
        new()
        {
            Id = "t3",
            Name = "Tillson T3 moving average",
            ShortName = "T3",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "Six EMAs in a chain blended into a smooth line that stays close to price; its slope reads as the trend.",
            Aliases = ["tillson", "tillsont3"],
            Parameters =
            [
                Period(5, 65),
                new(
                    "volumeFactor",
                    "How much smoothing, from 0 to 1.",
                    0.7m,
                    0,
                    1,
                    WholeNumber: false
                ),
            ],
            Outputs = [new("value", "T3", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            WarmupBars = args => Whole(args[0]) * 30,
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                [MovingAverageFormulas.T3(bars.Closes, Whole(args[0]), args[1])],
        },
        new()
        {
            Id = "smma",
            Name = "Smoothed moving average (SMMA)",
            ShortName = "SMMA",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "Wilder's smoothed average of the close, which RSI and ATR use; slower than the EMA of the same period.",
            Aliases =
            [
                "rma",
                "wilder",
                "wildersmoothing",
                "smoothedmovingaverage",
                "wildersmovingaverage",
            ],
            Parameters = [Period(14, 100)],
            Outputs = [new("value", "SMMA", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            // Recursive (Wilder): twenty periods, as RSI.
            WarmupBars = args => Whole(args[0]) * 20,
            ReadsBack = _ => null,
            Compute = (bars, args) => [MovingAverageFormulas.Smma(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "mcginley",
            Name = "McGinley dynamic",
            ShortName = "MD",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "An average that speeds up in falling markets and slows in rising ones to hug the close; price above it reads as an uptrend.",
            Aliases = ["mcginleydynamic", "md"],
            Parameters = [Period(14, 100)],
            Outputs = [new("value", "MD", TechnicalIndicatorUnit.Price, null, Overlay: true)],
            // Recursive at a speed the price sets, about one period's worth a day, so twenty periods.
            WarmupBars = args => Math.Max(PathWarmupBars, Whole(args[0]) * 20),
            ReadsBack = _ => null,
            Compute = (bars, args) => [MovingAverageFormulas.McGinley(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "linreg",
            Name = "Linear regression",
            ShortName = "LinReg",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "The least-squares line through the period's closes: its value on the day, and its slope in price per session; a rising slope reads as an uptrend.",
            Aliases = ["linearregression", "lsma", "linearregressioncurve"],
            Parameters = [Period(20, 400)],
            Outputs =
            [
                new("value", "Value", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("slope", "Slope", TechnicalIndicatorUnit.Price, 4, ReferenceLevels: ZeroLine),
            ],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) =>
                RegressionFormulas.LinearRegression(bars.Closes, Whole(args[0])),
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
            // Recursive: it prints four decimals of a difference, so ten slow periods and five signal periods; five slow
            // periods still moved the fourth decimal on a high-priced stock.
            WarmupBars = args =>
                Math.Min(
                    TechnicalIndicatorCatalog.MaxWarmupBars,
                    Whole(args[1]) * 10 + Whole(args[2]) * 5
                ),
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
            Id = "ppo",
            Name = "Percentage price oscillator (PPO)",
            ShortName = "PPO",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "MACD as a percent of the slow EMA, so stocks at any price compare; the line crossing above its signal reads as rising momentum.",
            Aliases = ["percentagepriceoscillator"],
            Parameters =
            [
                new("fastPeriod", "Days in the fast EMA.", 12, 2, 100),
                new("slowPeriod", "Days in the slow EMA.", 26, 3, 200),
                new("signalPeriod", "Days in the signal line's EMA of the PPO line.", 9, 2, 100),
            ],
            Outputs =
            [
                new("line", "Line", TechnicalIndicatorUnit.Ratio, 4, ReferenceLevels: ZeroLine),
                new("signal", "Signal", TechnicalIndicatorUnit.Ratio, 4),
                new(
                    "histogram",
                    "Histogram",
                    TechnicalIndicatorUnit.Ratio,
                    4,
                    Plot: TechnicalIndicatorPlot.Histogram
                ),
            ],
            // As MACD's.
            WarmupBars = args =>
                Math.Min(
                    TechnicalIndicatorCatalog.MaxWarmupBars,
                    Whole(args[1]) * 10 + Whole(args[2]) * 5
                ),
            ReadsBack = _ => null,
            Validate = args =>
                args[0] < args[1] ? null : "ppo fastPeriod must be below slowPeriod.",
            Compute = (bars, args) =>
                PriceOscillatorFormulas.Ppo(
                    bars.Closes,
                    Whole(args[0]),
                    Whole(args[1]),
                    Whole(args[2])
                ),
        },
        new()
        {
            Id = "apo",
            Name = "Absolute price oscillator (APO)",
            ShortName = "APO",
            Family = TechnicalIndicatorFamily.Trend,
            Reading =
                "The fast EMA minus the slow EMA in price units, the MACD line for any two periods; above 0 reads as an uptrend.",
            Aliases = ["absolutepriceoscillator"],
            Parameters =
            [
                new("fastPeriod", "Days in the fast EMA.", 12, 2, 100),
                new("slowPeriod", "Days in the slow EMA.", 26, 3, 200),
            ],
            Outputs =
            [
                new("value", "APO", TechnicalIndicatorUnit.Price, 4, ReferenceLevels: ZeroLine),
            ],
            // Recursive: it prints four decimals of a difference, so the slow EMA's seed gets ten periods to fade.
            WarmupBars = args => Whole(args[1]) * 10,
            ReadsBack = _ => null,
            Validate = args =>
                args[0] < args[1] ? null : "apo fastPeriod must be below slowPeriod.",
            Compute = (bars, args) =>
                [PriceOscillatorFormulas.Apo(bars.Closes, Whole(args[0]), Whole(args[1]))],
        },
        new()
        {
            Id = "adx",
            Name = "Average directional index (ADX)",
            ShortName = "ADX",
            Family = TechnicalIndicatorFamily.Trend,
            UsesRange = true,
            Reading =
                "ADX scores trend strength from 0 to 100, above 25 reads as trending; +DI above -DI reads as an uptrend. A previous close outside its day's traded range counts as at the nearer end.",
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
            // Recursive (Wilder, twice): ten periods left the seeds' weight near a hundred-thousandth, which still moved
            // the second decimal; twenty leave it below a billionth.
            WarmupBars = args => Whole(args[0]) * 20,
            ReadsBack = _ => null,
            Compute = (bars, args) => DirectionalFormulas.Adx(bars, Whole(args[0])),
        },
        new()
        {
            Id = "aroon",
            Name = "Aroon",
            ShortName = "Aroon",
            Family = TechnicalIndicatorFamily.Trend,
            UsesRange = true,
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
            Id = "vortex",
            Name = "Vortex indicator",
            ShortName = "VI",
            Family = TechnicalIndicatorFamily.Trend,
            UsesRange = true,
            Reading =
                "Upward against downward movement over the period's true range; VI+ crossing above VI- reads as a new uptrend. A previous close outside its day's traded range counts as at the nearer end.",
            Aliases = ["vi", "vortexindicator"],
            Parameters = [Period(14, 400)],
            Outputs =
            [
                new("plus", "VI+", TechnicalIndicatorUnit.Ratio, 4, ReferenceLevels: [1m]),
                new("minus", "VI-", TechnicalIndicatorUnit.Ratio, 4),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => DirectionalFormulas.Vortex(bars, Whole(args[0])),
        },
        new()
        {
            Id = "ichimoku",
            Name = "Ichimoku Cloud",
            ShortName = "Ichimoku",
            Family = TechnicalIndicatorFamily.Trend,
            UsesRange = true,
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
            UsesRange = true,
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
            UsesRange = true,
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
        new()
        {
            Id = "chandelier",
            Name = "Chandelier exit",
            ShortName = "CE",
            Family = TechnicalIndicatorFamily.Trend,
            UsesRange = true,
            Reading =
                "Trailing stops a set number of ATRs from the period's highest high (for a long position) and lowest low (for a short one); a close through one reads as the trend ending.",
            Aliases = ["chandelierexit", "ce"],
            Parameters =
            [
                Period(22, 100),
                new(
                    "multiplier",
                    "ATRs between the extreme and the stop.",
                    3,
                    0.1m,
                    10,
                    WholeNumber: false
                ),
            ],
            Outputs =
            [
                new("long", "Long", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("short", "Short", TechnicalIndicatorUnit.Price, null, Overlay: true),
            ],
            // Recursive through its ATR, warmed up as the atr indicator is.
            WarmupBars = args => Whole(args[0]) * 20,
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                TrailingStopFormulas.Chandelier(bars, Whole(args[0]), args[1]),
        },
        new()
        {
            Id = "pivots",
            Name = "Pivot points (traditional)",
            ShortName = "Pivots",
            Family = TechnicalIndicatorFamily.Trend,
            UsesRange = true,
            Reading =
                "Support (S) and resistance (R) levels in force on each day from the previous sessions' high, low and close; a close above P reads as strength.",
            Aliases = ["pivot", "pivotpoints", "floorpivots", "classicpivots", "standardpivots"],
            Parameters =
            [
                new(
                    "period",
                    "Sessions whose high, low and close set the levels; 1 is the previous session, 5 about a week.",
                    1,
                    1,
                    260
                ),
            ],
            Outputs =
            [
                new("pivot", "P", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r1", "R1", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r2", "R2", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r3", "R3", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s1", "S1", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s2", "S2", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s3", "S3", TechnicalIndicatorUnit.Price, null, Overlay: true),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => PivotFormulas.Classic(bars, Whole(args[0])),
        },
        new()
        {
            Id = "fibpivots",
            Name = "Fibonacci pivot points",
            ShortName = "FibPivots",
            Family = TechnicalIndicatorFamily.Trend,
            UsesRange = true,
            Reading =
                "Support and resistance at 0.382, 0.618 and 1 range from the pivot, in force on each day from the previous sessions.",
            Aliases = ["fibonaccipivots", "fibonaccipivotpoints", "fibpivot"],
            Parameters =
            [
                new(
                    "period",
                    "Sessions whose high, low and close set the levels; 1 is the previous session, 5 about a week.",
                    1,
                    1,
                    260
                ),
            ],
            Outputs =
            [
                new("pivot", "P", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r1", "R1", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r2", "R2", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r3", "R3", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s1", "S1", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s2", "S2", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s3", "S3", TechnicalIndicatorUnit.Price, null, Overlay: true),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => PivotFormulas.Fibonacci(bars, Whole(args[0])),
        },
        new()
        {
            Id = "camarilla",
            Name = "Camarilla pivot points",
            ShortName = "Camarilla",
            Family = TechnicalIndicatorFamily.Trend,
            UsesRange = true,
            Reading =
                "Tight support and resistance around the previous close, in force on each day; R3 and S3 read as reversal levels, R4 and S4 as breakouts.",
            Aliases = ["camarillapivots", "camarillapivotpoints"],
            Parameters =
            [
                new(
                    "period",
                    "Sessions whose high, low and close set the levels; 1 is the previous session, 5 about a week.",
                    1,
                    1,
                    260
                ),
            ],
            Outputs =
            [
                new("pivot", "P", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r1", "R1", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r2", "R2", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r3", "R3", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("r4", "R4", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s1", "S1", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s2", "S2", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s3", "S3", TechnicalIndicatorUnit.Price, null, Overlay: true),
                new("s4", "S4", TechnicalIndicatorUnit.Price, null, Overlay: true),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => PivotFormulas.Camarilla(bars, Whole(args[0])),
        },
    ];

    private static int HullReadsBack(IReadOnlyList<decimal> args) =>
        Whole(args[0]) + MovingAverageFormulas.HullRoot(Whole(args[0])) - 1;

    // Span B's window, drawn displacement − 1 sessions later, is the furthest any line reads.
    private static int IchimokuReadsBack(IReadOnlyList<decimal> args) =>
        Math.Max(Whole(args[0]), Math.Max(Whole(args[1]), Whole(args[2]))) + Whole(args[3]) - 1;
}
