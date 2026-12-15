namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>When two stated figures are one amount, or one amount a thousand- or million-fold apart.</summary>
public static class ScaleErrors
{
    private const decimal Tolerance = 0.05m;

    /// <summary>The factors a figure tagged in the wrong scale is off by.</summary>
    public static IReadOnlyList<decimal> Factors { get; } = [1_000m, 1_000_000m];

    /// <summary>Whether the two figures are a scale factor apart, in either direction.</summary>
    public static bool IsScaleOf(decimal value, decimal reference)
    {
        if (Math.Sign(value) != Math.Sign(reference))
            return false;
        foreach (var factor in Factors)
        {
            if (
                ApproximatelyEqual(value / factor, reference)
                || ApproximatelyEqual(value, reference / factor)
            )
                return true;
        }
        return false;
    }

    public static bool ApproximatelyEqual(decimal left, decimal right)
    {
        var denominator = Math.Max(Magnitude(left), Magnitude(right));
        return denominator > 0 && Magnitude(left - right) / denominator <= Tolerance;
    }

    public static decimal Magnitude(decimal value) =>
        value == decimal.MinValue ? decimal.MaxValue : Math.Abs(value);
}
