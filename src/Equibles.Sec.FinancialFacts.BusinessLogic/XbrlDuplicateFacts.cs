using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Settles the several renderings a report gives one fact, such as an amount in thousands in a
/// statement and in billions in the prose. Each rendering stands for every amount its
/// <c>decimals</c> would round to it, and they state one fact when a single amount fits all of them.
/// </summary>
public static class XbrlDuplicateFacts
{
    // A decimal carries 28 fractional digits, and no report rounds coarser than 10^20.
    private const int FinestDecimals = 28;
    private const int CoarsestDecimals = -20;

    /// <summary>
    /// The most precise of one fact's renderings, or null when they conflict: no single amount fits
    /// them all, or the most precise ones differ, where only document order could choose. Three
    /// renderings of which two pairs agree and one does not are therefore a conflict.
    /// </summary>
    public static T MostPreciseConsistent<T>(
        IReadOnlyCollection<T> renderings,
        Func<T, ParsedXbrlFact> factOf
    )
        where T : class
    {
        var finest = renderings.Max(rendering => Precision(factOf(rendering)));
        var values = renderings
            .Where(rendering => Precision(factOf(rendering)) == finest)
            .Select(rendering => factOf(rendering).Value)
            .Distinct()
            .Take(2)
            .ToList();
        if (values.Count > 1 || !ShareAnAmount(renderings.Select(factOf)))
            return null;

        // Among renderings of the same amount the one that states a precision says more about it.
        return renderings
            .Where(rendering => factOf(rendering).Value == values[0])
            .OrderByDescending(rendering => factOf(rendering).Decimals ?? int.MinValue)
            .First();
    }

    private static bool ShareAnAmount(IEnumerable<ParsedXbrlFact> facts)
    {
        var lowest = decimal.MinValue;
        var highest = decimal.MaxValue;
        foreach (var fact in facts)
        {
            var rounding = Rounding(Precision(fact));
            lowest = Math.Max(lowest, fact.Value - rounding);
            highest = Math.Min(highest, fact.Value + rounding);
        }
        return lowest <= highest;
    }

    // An amount without a stated precision is taken as exact, as one stated INF is.
    private static int Precision(ParsedXbrlFact fact) => fact.Decimals ?? int.MaxValue;

    /// <summary>Half of the last digit <paramref name="decimals"/> keeps: 500,000 for -6.</summary>
    private static decimal Rounding(int decimals)
    {
        if (decimals >= FinestDecimals)
            return 0m;
        var half = 0.5m;
        for (var place = Math.Max(decimals, CoarsestDecimals); place < 0; place++)
            half *= 10m;
        for (var place = 0; place < decimals; place++)
            half /= 10m;
        return half;
    }
}
