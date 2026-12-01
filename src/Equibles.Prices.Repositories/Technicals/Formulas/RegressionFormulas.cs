namespace Equibles.Prices.Repositories.Technicals.Formulas;

internal static class RegressionFormulas
{
    // The least-squares line through the `period` closes ending on each day: its value on that day (TradingView's
    // linear regression curve, TA-Lib's LINEARREG) and its slope per session.
    public static IReadOnlyList<IReadOnlyList<decimal?>> LinearRegression(
        IReadOnlyList<decimal> closes,
        int period
    )
    {
        var value = SeriesMath.Nulls(closes.Count);
        var slope = SeriesMath.Nulls(closes.Count);
        decimal n = period;
        var sumX = n * (n - 1) / 2;
        var sumXX = (n - 1) * n * (2 * n - 1) / 6;
        var denominator = n * sumXX - sumX * sumX;
        for (var i = period - 1; i < closes.Count; i++)
        {
            decimal sumY = 0,
                sumXY = 0;
            for (var x = 0; x < period; x++)
            {
                var y = closes[i - period + 1 + x];
                sumY += y;
                sumXY += x * y;
            }
            var rise = (n * sumXY - sumX * sumY) / denominator;
            slope[i] = rise;
            value[i] = (sumY - rise * sumX) / n + rise * (n - 1);
        }
        return [SeriesMath.Rounded(value), SeriesMath.Rounded(slope)];
    }
}
