using Equibles.Yahoo.Repositories.Technicals.Formulas;
using static Equibles.Yahoo.Repositories.Technicals.Catalog.CatalogArguments;

namespace Equibles.Yahoo.Repositories.Technicals.Catalog;

internal static class MomentumIndicators
{
    public static IReadOnlyList<TechnicalIndicatorDefinition> All { get; } =
    [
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
            Id = "stochrsi",
            Name = "Stochastic RSI",
            ShortName = "StochRSI",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "Where RSI sits in its own recent range, 0 to 100; above 80 reads overbought, below 20 oversold.",
            Aliases = ["stochasticrsi"],
            Parameters =
            [
                new("rsiPeriod", "Days in the RSI.", 14, 2, 100),
                new("stochPeriod", "Days in the RSI's high-low range.", 14, 2, 100),
                new("kPeriod", "Days averaged into %K.", 3, 1, 50),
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
            // Recursive through its RSI: RSI's ten periods, then the windows on top of it.
            WarmupBars = args =>
                Whole(args[0]) * 10 + Whole(args[1]) + Whole(args[2]) + Whole(args[3]),
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                OscillatorFormulas.StochRsi(
                    bars.Closes,
                    Whole(args[0]),
                    Whole(args[1]),
                    Whole(args[2]),
                    Whole(args[3])
                ),
        },
        new()
        {
            Id = "willr",
            Name = "Williams %R",
            ShortName = "%R",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "Where the close sits below the period's high, 0 to -100; above -20 reads overbought, below -80 oversold.",
            Aliases = ["williamsr", "williams%r", "%r", "williamspercentr"],
            Parameters = [Period(14, 400)],
            Outputs =
            [
                new("value", "%R", TechnicalIndicatorUnit.Ratio, 2, ReferenceLevels: [-20m, -80m]),
            ],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) => [OscillatorFormulas.WilliamsR(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "cci",
            Name = "Commodity channel index (CCI)",
            ShortName = "CCI",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The typical price's distance from its average in units of its mean deviation; above 100 reads overbought, below -100 oversold.",
            Aliases = ["commoditychannelindex"],
            Parameters = [Period(20, 400)],
            Outputs =
            [
                new(
                    "value",
                    "CCI",
                    TechnicalIndicatorUnit.Ratio,
                    2,
                    ReferenceLevels: [100m, -100m]
                ),
            ],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) => [OscillatorFormulas.Cci(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "mom",
            Name = "Momentum",
            ShortName = "MOM",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The close minus the close n sessions earlier; above 0 means the price rose over that span.",
            Aliases = ["momentum"],
            Parameters = [Lookback(10)],
            Outputs =
            [
                new("value", "MOM", TechnicalIndicatorUnit.Price, 4, ReferenceLevels: ZeroLine),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => [OscillatorFormulas.Momentum(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "roc",
            Name = "Rate of change (ROC)",
            ShortName = "ROC",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The percent change from the close n sessions earlier; its slope shows whether momentum is building or fading.",
            Aliases = ["rateofchange"],
            Parameters = [Lookback(9)],
            Outputs =
            [
                new("value", "ROC", TechnicalIndicatorUnit.Ratio, 2, ReferenceLevels: ZeroLine),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) =>
                [OscillatorFormulas.RateOfChange(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "ao",
            Name = "Awesome Oscillator",
            ShortName = "AO",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The fast average of the day's midpoint minus the slow one; above 0 reads as rising momentum.",
            Aliases = ["awesome", "awesomeoscillator"],
            Parameters =
            [
                new("fastPeriod", "Days in the fast average.", 5, 2, 100),
                new("slowPeriod", "Days in the slow average.", 34, 3, 400),
            ],
            Outputs =
            [
                new(
                    "value",
                    "AO",
                    TechnicalIndicatorUnit.Price,
                    4,
                    ReferenceLevels: ZeroLine,
                    Plot: TechnicalIndicatorPlot.Histogram
                ),
            ],
            WarmupBars = args => Whole(args[1]) - 1,
            ReadsBack = args => Whole(args[1]),
            Validate = args => args[0] < args[1] ? null : "ao fastPeriod must be below slowPeriod.",
            Compute = (bars, args) =>
                [OscillatorFormulas.Awesome(bars, Whole(args[0]), Whole(args[1]))],
        },
        new()
        {
            Id = "uo",
            Name = "Ultimate Oscillator",
            ShortName = "UO",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "Buying pressure over three spans weighted toward the shortest, 0 to 100; above 70 reads overbought, below 30 oversold.",
            Aliases = ["ultimate", "ultimateoscillator"],
            Parameters =
            [
                new("fastPeriod", "Days in the shortest span.", 7, 1, 100),
                new("middlePeriod", "Days in the middle span.", 14, 2, 200),
                new("slowPeriod", "Days in the longest span.", 28, 3, 400),
            ],
            Outputs =
            [
                new(
                    "value",
                    "UO",
                    TechnicalIndicatorUnit.Index,
                    2,
                    ReferenceLevels: Oversold30Overbought70
                ),
            ],
            WarmupBars = args => Whole(args[2]),
            ReadsBack = args => Whole(args[2]) + 1,
            Validate = args =>
                args[0] < args[1] && args[1] < args[2]
                    ? null
                    : "uo fastPeriod must be below middlePeriod, and middlePeriod below slowPeriod.",
            Compute = (bars, args) =>
                [OscillatorFormulas.Ultimate(bars, Whole(args[0]), Whole(args[1]), Whole(args[2]))],
        },
        new()
        {
            Id = "bbp",
            Name = "Bull Bear Power",
            ShortName = "BBP",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The high and the low against the EMA of the close (Elder's bull and bear power) added together; above 0 reads as buyers in control.",
            Aliases = ["bullbearpower", "elderray", "elderrayindex"],
            Parameters = [Period(13, 200)],
            Outputs =
            [
                new(
                    "power",
                    "Power",
                    TechnicalIndicatorUnit.Price,
                    4,
                    ReferenceLevels: ZeroLine,
                    Plot: TechnicalIndicatorPlot.Histogram
                ),
                new(
                    "bull",
                    "Bull",
                    TechnicalIndicatorUnit.Price,
                    4,
                    Plot: TechnicalIndicatorPlot.TableOnly
                ),
                new(
                    "bear",
                    "Bear",
                    TechnicalIndicatorUnit.Price,
                    4,
                    Plot: TechnicalIndicatorPlot.TableOnly
                ),
            ],
            // Recursive through its EMA, warmed up as the ema indicator is.
            WarmupBars = args => Whole(args[0]) * 5,
            ReadsBack = _ => null,
            Compute = (bars, args) => OscillatorFormulas.BullBearPower(bars, Whole(args[0])),
        },
    ];
}
