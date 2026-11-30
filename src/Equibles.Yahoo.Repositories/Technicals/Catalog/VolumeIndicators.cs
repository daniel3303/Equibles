using Equibles.Yahoo.Repositories.Technicals.Formulas;
using static Equibles.Yahoo.Repositories.Technicals.Catalog.CatalogArguments;

namespace Equibles.Yahoo.Repositories.Technicals.Catalog;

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
    ];
}
