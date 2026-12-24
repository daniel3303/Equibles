using System.Numerics;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Settles the several renderings a report gives one fact, such as an amount in thousands in a
/// statement and in billions in the prose. Each rendering stands for every amount its
/// <c>decimals</c> would round to it, and they state one fact when a single amount fits all of them.
/// </summary>
public static class XbrlDuplicateFacts
{
    // The bounds are whole numbers of 10^-29, half of the last digit a decimal can carry, so every
    // one is exact. Rounding finer than that moves no amount, and half of 10^30 spans them all.
    private const int BoundDigits = 29;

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

    /// <summary>
    /// The most precise of one fact's renderings, or null when any two state different values.
    /// </summary>
    public static T Unanimous<T>(IReadOnlyCollection<T> renderings, Func<T, ParsedXbrlFact> factOf)
        where T : class =>
        renderings.Select(rendering => factOf(rendering).Value).Distinct().Take(2).Count() == 1
            ? renderings
                .OrderByDescending(rendering => factOf(rendering).Decimals ?? int.MinValue)
                .First()
            : null;

    private static bool ShareAnAmount(IEnumerable<ParsedXbrlFact> facts)
    {
        BigInteger? lowest = null;
        BigInteger? highest = null;
        foreach (var fact in facts)
        {
            var decimals = Precision(fact);
            if (decimals <= -BoundDigits - 1)
                continue;
            var rounding =
                decimals >= BoundDigits
                    ? BigInteger.Zero
                    : 5 * BigInteger.Pow(10, BoundDigits - 1 - decimals);
            var value = InBoundUnits(fact.Value);
            lowest = lowest is { } low ? BigInteger.Max(low, value - rounding) : value - rounding;
            highest = highest is { } high
                ? BigInteger.Min(high, value + rounding)
                : value + rounding;
        }
        return lowest is null || lowest <= highest;
    }

    private static BigInteger InBoundUnits(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var digits =
            (new BigInteger((uint)bits[2]) << 64)
            + (new BigInteger((uint)bits[1]) << 32)
            + (uint)bits[0];
        var units = digits * BigInteger.Pow(10, BoundDigits - value.Scale);
        return value < 0 ? -units : units;
    }

    // An amount without a stated precision is taken as exact, as one stated INF is.
    private static int Precision(ParsedXbrlFact fact) => fact.Decimals ?? int.MaxValue;
}
