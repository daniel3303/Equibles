namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// The net asset value and market price per share one Form N-CEN report states for the end of the
/// fund's fiscal year, and the premium or discount they imply. Never mixed with another price.
/// </summary>
public sealed record NCenPerShareValues(decimal? NavPerShare, decimal? MarketPricePerShare)
{
    /// <summary>
    /// (market price - net asset value) / net asset value, in percent to two decimals: negative at a
    /// discount, null unless the report states both values.
    /// </summary>
    public decimal? PremiumOrDiscountPercent =>
        NavPerShare is > 0 && MarketPricePerShare != null
            ? Math.Round(
                (MarketPricePerShare.Value - NavPerShare.Value) / NavPerShare.Value * 100m,
                2,
                MidpointRounding.AwayFromZero
            )
            : null;
}
