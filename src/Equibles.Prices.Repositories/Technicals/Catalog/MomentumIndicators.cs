using Equibles.Prices.Repositories.Technicals.Formulas;
using static Equibles.Prices.Repositories.Technicals.Catalog.CatalogArguments;

namespace Equibles.Prices.Repositories.Technicals.Catalog;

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
            // Recursive (Wilder): ten periods left the seed's weight near a hundred-thousandth, which still moved the
            // second decimal after a sharp swing; twenty leave it below a billionth.
            WarmupBars = args => Whole(args[0]) * 20,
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
            UsesRange = true,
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
            // Recursive through its RSI: RSI's twenty periods, then the windows on top of it.
            WarmupBars = args =>
                Math.Min(
                    TechnicalIndicatorCatalog.MaxWarmupBars,
                    Whole(args[0]) * 20 + Whole(args[1]) + Whole(args[2]) + Whole(args[3])
                ),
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
            UsesRange = true,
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
            UsesRange = true,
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
            UsesRange = true,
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
            UsesRange = true,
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
            UsesRange = true,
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
            // Recursive through its EMA, and it prints four decimals of a distance from it, so the seed gets ten
            // periods to fade.
            WarmupBars = args => Whole(args[0]) * 10,
            ReadsBack = _ => null,
            Compute = (bars, args) => OscillatorFormulas.BullBearPower(bars, Whole(args[0])),
        },
        new()
        {
            Id = "trix",
            Name = "TRIX",
            ShortName = "TRIX",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The daily percent change of a triple EMA, which filters out short swings; above 0 and rising reads as building momentum.",
            Aliases = ["tripleexponentialaverage"],
            Parameters =
            [
                Period(15, 100),
                new("signalPeriod", "Days in the signal line's EMA of TRIX.", 9, 2, 100),
            ],
            Outputs =
            [
                new("line", "Line", TechnicalIndicatorUnit.Ratio, 4, ReferenceLevels: ZeroLine),
                new("signal", "Signal", TechnicalIndicatorUnit.Ratio, 4),
            ],
            WarmupBars = args => Whole(args[0]) * 15 + Whole(args[1]) * 5,
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                PriceOscillatorFormulas.Trix(bars.Closes, Whole(args[0]), Whole(args[1])),
        },
        new()
        {
            Id = "cmo",
            Name = "Chande momentum oscillator (CMO)",
            ShortName = "CMO",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "Up moves minus down moves over their sum, from -100 to 100; above 50 reads overbought, below -50 oversold.",
            Aliases = ["chande", "chandemomentumoscillator"],
            Parameters = [Period(9, 400)],
            Outputs =
            [
                new("value", "CMO", TechnicalIndicatorUnit.Ratio, 2, ReferenceLevels: [50m, -50m]),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => [OscillatorFormulas.Cmo(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "dpo",
            Name = "Detrended price oscillator (DPO)",
            ShortName = "DPO",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The close against a simple average from half a period earlier, which strips out the trend to show its cycles; above 0 reads above the cycle's middle.",
            Aliases = ["detrendedpriceoscillator"],
            Parameters = [Period(21, 400)],
            Outputs =
            [
                new("value", "DPO", TechnicalIndicatorUnit.Price, null, ReferenceLevels: ZeroLine),
            ],
            WarmupBars = args => DpoReadsBack(args) - 1,
            ReadsBack = args => DpoReadsBack(args),
            Compute = (bars, args) => [PriceOscillatorFormulas.Dpo(bars.Closes, Whole(args[0]))],
        },
        new()
        {
            Id = "coppock",
            Name = "Coppock curve",
            ShortName = "Coppock",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "A weighted average of a long and a short rate of change; turning up from below 0 reads as the start of a recovery.",
            Aliases = ["coppockcurve"],
            Parameters =
            [
                new("wmaPeriod", "Days in the weighted average.", 10, 1, 200),
                new("longPeriod", "Sessions back for the long rate of change.", 14, 1, 400),
                new("shortPeriod", "Sessions back for the short rate of change.", 11, 1, 400),
            ],
            Outputs =
            [
                new("value", "Coppock", TechnicalIndicatorUnit.Ratio, 2, ReferenceLevels: ZeroLine),
            ],
            WarmupBars = args => CoppockReadsBack(args) - 1,
            ReadsBack = args => CoppockReadsBack(args),
            Compute = (bars, args) =>
                [
                    PriceOscillatorFormulas.Coppock(
                        bars.Closes,
                        Whole(args[0]),
                        Whole(args[1]),
                        Whole(args[2])
                    ),
                ],
        },
        new()
        {
            Id = "kst",
            Name = "Know Sure Thing (KST)",
            ShortName = "KST",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "Four smoothed rates of change weighted toward the longest; the line crossing above its signal reads as rising momentum.",
            Aliases = ["knowsurething"],
            Parameters =
            [
                new("roc1", "Sessions back for the first rate of change.", 10, 1, 300),
                new("roc2", "Sessions back for the second rate of change.", 15, 1, 300),
                new("roc3", "Sessions back for the third rate of change.", 20, 1, 300),
                new("roc4", "Sessions back for the fourth rate of change.", 30, 1, 300),
                new("sma1", "Days averaged into the first rate of change.", 10, 1, 100),
                new("sma2", "Days averaged into the second rate of change.", 10, 1, 100),
                new("sma3", "Days averaged into the third rate of change.", 10, 1, 100),
                new("sma4", "Days averaged into the fourth rate of change.", 15, 1, 100),
                new("signalPeriod", "Days in the signal line's simple average.", 9, 1, 100),
            ],
            Outputs =
            [
                new("line", "Line", TechnicalIndicatorUnit.Ratio, 2, ReferenceLevels: ZeroLine),
                new("signal", "Signal", TechnicalIndicatorUnit.Ratio, 2),
            ],
            WarmupBars = args => KstReadsBack(args) - 1,
            ReadsBack = args => KstReadsBack(args),
            Compute = (bars, args) =>
                PriceOscillatorFormulas.Kst(
                    bars.Closes,
                    args.Take(4).Select(Whole).ToList(),
                    args.Skip(4).Take(4).Select(Whole).ToList(),
                    Whole(args[8])
                ),
        },
        new()
        {
            Id = "crsi",
            Name = "Connors RSI",
            ShortName = "CRSI",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The mean of a short RSI, an RSI of the up or down streak and the rank of today's change, 0 to 100; above 90 reads overbought, below 10 oversold.",
            Aliases = ["connors", "connorsrsi"],
            Parameters =
            [
                new("rsiPeriod", "Days in the RSI of the close.", 3, 2, 100),
                new("streakPeriod", "Days in the RSI of the streak.", 2, 2, 100),
                new("rankPeriod", "Previous days today's change is ranked against.", 100, 2, 400),
            ],
            Outputs =
            [
                new("value", "CRSI", TechnicalIndicatorUnit.Index, 2, ReferenceLevels: [90m, 10m]),
            ],
            // The rank's window, then twenty periods of the longer RSI, as RSI itself warms up.
            WarmupBars = args =>
                Math.Min(
                    TechnicalIndicatorCatalog.MaxWarmupBars,
                    Whole(args[2]) + 1 + Math.Max(Whole(args[0]), Whole(args[1])) * 20
                ),
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                [
                    OscillatorFormulas.ConnorsRsi(
                        bars.Closes,
                        Whole(args[0]),
                        Whole(args[1]),
                        Whole(args[2])
                    ),
                ],
        },
        new()
        {
            Id = "bop",
            Name = "Balance of power (BOP)",
            ShortName = "BOP",
            Family = TechnicalIndicatorFamily.Momentum,
            UsesRange = true,
            UsesOpen = true,
            Reading =
                "The close's distance from the open over the day's range, from -1 to 1; above 0 reads as buyers in control.",
            Aliases = ["balanceofpower"],
            Outputs =
            [
                new("value", "BOP", TechnicalIndicatorUnit.Ratio, 4, ReferenceLevels: ZeroLine),
            ],
            WarmupBars = _ => 0,
            ReadsBack = _ => 1,
            Compute = (bars, _) => [OscillatorFormulas.BalanceOfPower(bars)],
        },
        new()
        {
            Id = "tsi",
            Name = "True strength index (TSI)",
            ShortName = "TSI",
            Family = TechnicalIndicatorFamily.Momentum,
            Reading =
                "The double-smoothed daily change over its double-smoothed size, from -100 to 100; above 0 and the line above its signal read as rising momentum.",
            Aliases = ["truestrengthindex"],
            Parameters =
            [
                new("longPeriod", "Days in the first EMA.", 25, 2, 100),
                new("shortPeriod", "Days in the second EMA.", 13, 2, 100),
                new("signalPeriod", "Days in the signal line's EMA.", 13, 2, 100),
            ],
            Outputs =
            [
                new("line", "Line", TechnicalIndicatorUnit.Ratio, 2, ReferenceLevels: ZeroLine),
                new("signal", "Signal", TechnicalIndicatorUnit.Ratio, 2),
            ],
            WarmupBars = args =>
                Math.Min(
                    TechnicalIndicatorCatalog.MaxWarmupBars,
                    (Whole(args[0]) + Whole(args[1])) * 10 + Whole(args[2]) * 5
                ),
            ReadsBack = _ => null,
            Compute = (bars, args) =>
                PriceOscillatorFormulas.Tsi(
                    bars.Closes,
                    Whole(args[0]),
                    Whole(args[1]),
                    Whole(args[2])
                ),
        },
        new()
        {
            Id = "fisher",
            Name = "Fisher transform",
            ShortName = "Fisher",
            Family = TechnicalIndicatorFamily.Momentum,
            UsesRange = true,
            Reading =
                "Where the day's midpoint sits in its recent range, stretched so turns stand out; extremes beyond ±1.5 and the line crossing its trigger read as turning points.",
            Aliases = ["fishertransform", "ehlersfisher"],
            Parameters = [Period(9, 200)],
            Outputs =
            [
                new(
                    "fisher",
                    "Fisher",
                    TechnicalIndicatorUnit.Ratio,
                    4,
                    ReferenceLevels: [1.5m, -1.5m]
                ),
                new("trigger", "Trigger", TechnicalIndicatorUnit.Ratio, 4),
            ],
            // Recursive: each day keeps 0.67 and half of the day before, so sixty days after the window leave the
            // start's weight below a billionth.
            WarmupBars = args => Whole(args[0]) + 60,
            ReadsBack = _ => null,
            Compute = (bars, args) => OscillatorFormulas.Fisher(bars, Whole(args[0])),
        },
    ];

    private static int DpoReadsBack(IReadOnlyList<decimal> args) =>
        Whole(args[0]) + PriceOscillatorFormulas.DpoShift(Whole(args[0]));

    // The longer rate of change's look-back, then the weighted average's window over it.
    private static int CoppockReadsBack(IReadOnlyList<decimal> args) =>
        Math.Max(Whole(args[1]), Whole(args[2])) + Whole(args[0]);

    // The longest smoothed rate of change, then the signal's window over the sum.
    private static int KstReadsBack(IReadOnlyList<decimal> args) =>
        Enumerable.Range(0, 4).Max(k => Whole(args[k]) + Whole(args[k + 4])) + Whole(args[8]) - 1;
}
