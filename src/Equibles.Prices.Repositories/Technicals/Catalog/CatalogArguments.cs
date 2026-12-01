namespace Equibles.Prices.Repositories.Technicals.Catalog;

// What the family catalogues share: the usual period parameter, whole-number reads of an argument, the
// conventional guide levels, and the fixed warm-up of an indicator whose path depends on where it starts.
internal static class CatalogArguments
{
    // A trailing stop carries its trend from wherever its run starts; once both runs have turned twice they agree,
    // and about a year of sessions holds several turns.
    public const int PathWarmupBars = 250;

    public static readonly IReadOnlyList<decimal> Oversold30Overbought70 = [70m, 30m];
    public static readonly IReadOnlyList<decimal> Oversold20Overbought80 = [80m, 20m];
    public static readonly IReadOnlyList<decimal> ZeroLine = [0m];

    public static TechnicalIndicatorParameter Period(decimal defaultValue, decimal max) =>
        new("period", "Days in the window.", defaultValue, 2, max);

    public static TechnicalIndicatorParameter Lookback(decimal defaultValue) =>
        new("period", "Sessions back to the close compared against.", defaultValue, 1, 400);

    public static int Whole(decimal value) => (int)value;
}
