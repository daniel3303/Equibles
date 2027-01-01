using Equibles.Prices.Repositories.Technicals.Formulas;
using static Equibles.Prices.Repositories.Technicals.Catalog.CatalogArguments;

namespace Equibles.Prices.Repositories.Technicals.Catalog;

internal static class VolumeIndicators
{
    public static IReadOnlyList<TechnicalIndicatorDefinition> All { get; } =
    [
        new()
        {
            Id = "obv",
            Name = "On-balance volume (OBV)",
            ShortName = "OBV",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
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
        new()
        {
            Id = "adl",
            Name = "Accumulation/distribution line (A/D)",
            ShortName = "ADL",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            UsesRange = true,
            Reading =
                "A running total of each day's volume weighted by where the close sits in its range; read its slope, not its level.",
            Aliases = ["ad", "accumulationdistribution", "accumulationdistributionline", "adline"],
            Outputs = [new("value", "ADL", TechnicalIndicatorUnit.Shares, 0)],
            Anchored = true,
            WarmupBars = _ => 0,
            ReadsBack = _ => null,
            Compute = (bars, _) => [MoneyFlowFormulas.Adl(bars)],
        },
        new()
        {
            Id = "pvt",
            Name = "Price volume trend (PVT)",
            ShortName = "PVT",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            Reading =
                "A running total of each day's volume times its percent change in the close; read its slope, not its level.",
            Aliases = ["pricevolumetrend", "vpt", "volumepricetrend"],
            Outputs = [new("value", "PVT", TechnicalIndicatorUnit.Shares, 0)],
            Anchored = true,
            WarmupBars = _ => 0,
            ReadsBack = _ => null,
            Compute = (bars, _) => [MoneyFlowFormulas.Pvt(bars)],
        },
        new()
        {
            Id = "cho",
            Name = "Chaikin oscillator",
            ShortName = "CHO",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            UsesRange = true,
            Reading =
                "The fast EMA of the accumulation/distribution line minus the slow one; above 0 reads as buying pressure building.",
            Aliases = ["chaikinosc", "chaikinoscillator"],
            Parameters =
            [
                new("fastPeriod", "Days in the fast EMA.", 3, 2, 100),
                new("slowPeriod", "Days in the slow EMA.", 10, 3, 100),
            ],
            Outputs =
            [
                new("value", "CHO", TechnicalIndicatorUnit.Shares, 0, ReferenceLevels: ZeroLine),
            ],
            // Recursive: twenty slow periods, since the line it averages runs to billions of shares on a heavily traded
            // stock and its seed starts that far off.
            WarmupBars = args => Whole(args[1]) * 20,
            ReadsBack = _ => null,
            Validate = args =>
                args[0] < args[1] ? null : "cho fastPeriod must be below slowPeriod.",
            Compute = (bars, args) =>
                [MoneyFlowFormulas.ChaikinOscillator(bars, Whole(args[0]), Whole(args[1]))],
        },
        new()
        {
            Id = "mfi",
            Name = "Money flow index (MFI)",
            ShortName = "MFI",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            UsesRange = true,
            Reading =
                "A volume-weighted RSI of the typical price, 0 to 100; above 80 reads overbought, below 20 oversold.",
            Aliases = ["moneyflowindex"],
            Parameters = [Period(14, 200)],
            Outputs =
            [
                new(
                    "value",
                    "MFI",
                    TechnicalIndicatorUnit.Index,
                    2,
                    ReferenceLevels: Oversold20Overbought80
                ),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => [MoneyFlowFormulas.Mfi(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "cmf",
            Name = "Chaikin Money Flow (CMF)",
            ShortName = "CMF",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            UsesRange = true,
            Reading =
                "Volume weighted by where each close sits in its day's range, from -1 to 1; above 0 reads as buying pressure.",
            Aliases = ["chaikinmoneyflow"],
            Parameters = [Period(20, 400)],
            Outputs =
            [
                new("value", "CMF", TechnicalIndicatorUnit.Ratio, 4, ReferenceLevels: ZeroLine),
            ],
            WarmupBars = args => Whole(args[0]) - 1,
            ReadsBack = args => Whole(args[0]),
            Compute = (bars, args) => [MoneyFlowFormulas.Cmf(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "rvol",
            Name = "Relative volume",
            ShortName = "RVOL",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            Reading =
                "The day's volume over the average of the sessions before it; above 1 reads as heavier trading than usual, above 2 as a spike.",
            Aliases = ["relativevolume", "relvol"],
            Parameters = [Period(20, 400)],
            Outputs =
            [
                new("value", "RVOL", TechnicalIndicatorUnit.Ratio, 2, ReferenceLevels: [1m]),
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => [MoneyFlowFormulas.RelativeVolume(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "force",
            Name = "Force index",
            ShortName = "FI",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            Reading =
                "Elder's EMA of each day's change in the close times its volume, in the listing's price unit times shares; above 0 reads as buyers in control.",
            Aliases = ["fi", "forceindex", "elderforceindex", "efi"],
            Parameters = [Period(13, 100)],
            Outputs =
            [
                new("value", "FI", TechnicalIndicatorUnit.Value, 0, ReferenceLevels: ZeroLine),
            ],
            // Recursive: it prints whole units of a figure in the billions on a heavily traded stock, so twenty periods.
            WarmupBars = args => Whole(args[0]) * 20,
            ReadsBack = _ => null,
            Compute = (bars, args) => [MoneyFlowFormulas.ForceIndex(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "eom",
            Name = "Ease of movement (EOM)",
            ShortName = "EOM",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            UsesRange = true,
            Reading =
                "How far the price moved for the volume traded, averaged; above 0 reads as the price rising easily, near 0 as heavy trading for little move.",
            Aliases = ["emv", "easeofmovement"],
            Parameters = [Period(14, 400)],
            Outputs =
            [
                // The price move times the day's range over its volume: price squared over volume.
                new("value", "EOM", TechnicalIndicatorUnit.Ratio, 4, ReferenceLevels: ZeroLine)
                {
                    PriceDegree = 2,
                    VolumeDegree = -1,
                },
            ],
            WarmupBars = args => Whole(args[0]),
            ReadsBack = args => Whole(args[0]) + 1,
            Compute = (bars, args) => [MoneyFlowFormulas.EaseOfMovement(bars, Whole(args[0]))],
        },
        new()
        {
            Id = "vo",
            Name = "Volume oscillator",
            ShortName = "VO",
            Family = TechnicalIndicatorFamily.Volume,
            UsesVolume = true,
            Reading =
                "The fast EMA of volume against the slow one, in percent; above 0 reads as volume rising.",
            Aliases = ["volumeoscillator", "volosc"],
            Parameters =
            [
                new("fastPeriod", "Days in the fast EMA.", 5, 2, 100),
                new("slowPeriod", "Days in the slow EMA.", 10, 3, 200),
            ],
            Outputs =
            [
                new("value", "VO", TechnicalIndicatorUnit.Ratio, 2, ReferenceLevels: ZeroLine),
            ],
            WarmupBars = args => Whole(args[1]) * 10,
            ReadsBack = _ => null,
            Validate = args => args[0] < args[1] ? null : "vo fastPeriod must be below slowPeriod.",
            Compute = (bars, args) =>
                [MoneyFlowFormulas.VolumeOscillator(bars, Whole(args[0]), Whole(args[1]))],
        },
    ];
}
