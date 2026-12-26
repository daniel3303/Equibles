using System.Globalization;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// How many filers of one number at a quarter-end report the other number at another, and with what
/// quantity.
/// </summary>
/// <param name="Before">Filers of the old number.</param>
/// <param name="After">Filers of the other number.</param>
/// <param name="Common">Filers of both.</param>
/// <param name="SameCount">Common filers whose two quantities are equal.</param>
/// <param name="AtRatio">Common filers whose two quantities are at the pair's ratio.</param>
/// <param name="Ratio">New shares for each old one, "1/10" for one in ten; null when no filer is at one.</param>
public sealed record HolderContinuityFigures(
    int Before,
    int After,
    int Common,
    int SameCount,
    int AtRatio,
    string Ratio
)
{
    // The thresholds were set on recorded changes of number and on unrelated companies: no unrelated
    // pair had more than one filer at the same count or three at one ratio.
    private const int ShownSameCount = 3;
    private const int ShownAtRatio = 5;
    private const int SuccessionSameCount = 5;
    private const int MatchedPercent = 5;
    private const int ContradictedCommon = 100;
    private const int ContradictedPercent = 2;

    // A quantity below this, or in round lots, is one that strangers share.
    private const long SmallestQuantity = 100;
    private const long RoundLot = 100;

    private const long LargestDenominator = 10_000;
    private const int PositionsTried = 5;

    public int Matches => SameCount + AtRatio;

    /// <summary>So many filers hold both, and so few at matching quantities, that they are not the same holders.</summary>
    public bool Contradicted =>
        Common >= ContradictedCommon && 100L * Matches < (long)ContradictedPercent * Common;

    public bool Shown => IsEnough && (SameCount >= ShownSameCount || AtRatio >= ShownAtRatio);

    /// <summary>Shown strongly enough for a share that moved to another registrant.</summary>
    public bool ShownForSuccession => IsEnough && SameCount >= SuccessionSameCount;

    /// <summary>Shown strongly enough where no document rules out that the old share was cancelled.</summary>
    public CancelledShareBar CancelledShare =>
        2L * Common < Before ? CancelledShareBar.NotPassed
        : ShownForSuccession ? CancelledShareBar.Passed
        : IsEnough && AtRatio >= ShownAtRatio ? CancelledShareBar.PassedByRatio
        : CancelledShareBar.NotPassed;

    private bool IsEnough =>
        Common > 0 && 100L * Matches >= (long)MatchedPercent * Common && !Contradicted;

    /// <param name="before">The shares each filer reports for the old number.</param>
    /// <param name="after">The shares each filer reports for the other number.</param>
    public static HolderContinuityFigures Compare(
        IReadOnlyDictionary<string, long> before,
        IReadOnlyDictionary<string, long> after
    )
    {
        var common = 0;
        var same = 0;
        var changed = new List<(long Old, long New)>();
        foreach (var (filer, old) in before)
        {
            if (!after.TryGetValue(filer, out var now))
                continue;
            common++;
            if (!IsTelling(old) || !IsTelling(now))
                continue;
            if (old == now)
                same++;
            else
                changed.Add((old, now));
        }
        var (atRatio, ratio) = MostAtOneRatio(changed);
        return new(before.Count, after.Count, common, same, atRatio, ratio);
    }

    private static bool IsTelling(long quantity) =>
        quantity >= SmallestQuantity && quantity % RoundLot != 0;

    // The most frequent ratio in thousandths, half up, then the fraction near it that most filers match.
    // The largest positions state it best, as each is rounded to a whole share. Whole numbers and the
    // tie-break make the answer independent of the order of the filers.
    private static (int Filers, string Ratio) MostAtOneRatio(
        IReadOnlyCollection<(long Old, long New)> changed
    )
    {
        var frequent = changed
            .Where(pair => (Int128)pair.New * 1000 >= pair.Old)
            .GroupBy(pair => ((Int128)pair.New * 2000 + pair.Old) / ((Int128)pair.Old * 2))
            .OrderByDescending(group => group.Count())
            .ThenByDescending(group => group.Max())
            .FirstOrDefault();
        var best = (Filers: 0, Ratio: (string)null);
        if (frequent == null)
            return best;
        foreach (var (old, now) in frequent.OrderDescending().Take(PositionsTried))
        {
            var (numerator, denominator) = NearestFraction(now, old);
            var filers = changed.Count(pair => IsAt(pair, numerator, denominator));
            if (filers > best.Filers)
                best = (filers, Describe(numerator, denominator));
        }
        return best;
    }

    // Within one share, or a thousandth of the count: a filer that adds up several accounts rounds
    // each of them.
    private static bool IsAt((long Old, long New) pair, long numerator, long denominator)
    {
        var distance = Int128.Abs((Int128)pair.New * denominator - (Int128)pair.Old * numerator);
        return distance * 1000 <= (Int128)Math.Max(1000, pair.New) * denominator;
    }

    // The fraction nearest to the ratio whose denominator is small enough to be a split's, by
    // continued fractions.
    private static (long Numerator, long Denominator) NearestFraction(
        long numerator,
        long denominator
    )
    {
        var divisor = GreatestCommonDivisor(numerator, denominator);
        (numerator, denominator) = (numerator / divisor, denominator / divisor);
        if (denominator <= LargestDenominator)
            return (numerator, denominator);
        var (p0, q0, p1, q1) = (0L, 1L, 1L, 0L);
        var (n, d) = (numerator, denominator);
        while (true)
        {
            var whole = n / d;
            var q2 = q0 + whole * q1;
            if (q2 > LargestDenominator)
                break;
            (p0, q0, p1, q1) = (p1, q1, p0 + whole * p1, q2);
            (n, d) = (d, n - whole * d);
        }
        var steps = (LargestDenominator - q0) / q1;
        var (p, q) = (p0 + steps * p1, q0 + steps * q1);
        // |p1/q1 - ratio| <= |p/q - ratio|
        var nearer =
            Int128.Abs((Int128)p1 * denominator - (Int128)numerator * q1) * q
            <= Int128.Abs((Int128)p * denominator - (Int128)numerator * q) * q1;
        return nearer ? (p1, q1) : (p, q);
    }

    private static long GreatestCommonDivisor(long one, long other)
    {
        while (other != 0)
            (one, other) = (other, one % other);
        return one;
    }

    private static string Describe(long numerator, long denominator) =>
        denominator == 1
            ? numerator.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{numerator}/{denominator}");
}
