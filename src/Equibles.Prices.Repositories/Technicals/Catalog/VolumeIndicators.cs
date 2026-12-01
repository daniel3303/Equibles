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
            Id = "cho",
            Name = "Chaikin oscillator",
            ShortName = "CHO",
            Family = TechnicalIndicatorFamily.Volume,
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
    ];
}
