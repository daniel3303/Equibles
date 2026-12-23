using System.Numerics;

namespace Equibles.InsiderTrading.Mcp.Totals;

// A dollar amount no .NET decimal holds: stored prices carry up to 28 decimals, so a sum of them needs more digits. It
// is kept as a whole count of 10^-28 dollars and rounded once, half up, to what the answer prints.
internal readonly record struct ExactDollars(BigInteger Units)
{
    private const decimal UnitsPerDollar = 1e28m;

    public static ExactDollars From(decimal wholeDollars, decimal fraction) =>
        new(
            new BigInteger(wholeDollars) * new BigInteger(UnitsPerDollar)
                + new BigInteger(fraction * UnitsPerDollar)
        );

    public static ExactDollars Sum(IEnumerable<ExactDollars> amounts) =>
        new(amounts.Aggregate(BigInteger.Zero, (sum, amount) => sum + amount.Units));

    public decimal ToWholeDollars() => (decimal)Rounded(Units, new BigInteger(UnitsPerDollar));

    // To four decimals.
    public decimal PerShare(decimal shares) =>
        (decimal)Rounded(Units * 10_000, new BigInteger(shares) * new BigInteger(UnitsPerDollar))
        / 10_000m;

    private static BigInteger Rounded(BigInteger amount, BigInteger divisor) =>
        (2 * amount + divisor) / (2 * divisor);
}
