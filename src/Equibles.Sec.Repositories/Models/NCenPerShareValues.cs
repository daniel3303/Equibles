namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// The net asset value and market price per share one Form N-CEN report states for the end of the
/// fund's fiscal year, and the premium or discount they imply. Never mixed with another price.
/// </summary>
public sealed record NCenPerShareValues(decimal? NavPerShare, decimal? MarketPricePerShare)
{
    public decimal? NavPerShare { get; } = NavPerShare is > 0 ? NavPerShare : null;
    public decimal? MarketPricePerShare { get; } =
        MarketPricePerShare is > 0 ? MarketPricePerShare : null;

    /// <summary>Negative at a discount, null unless both amounts and their ratio are usable.</summary>
    public decimal? PremiumOrDiscountPercent
    {
        get
        {
            if (NavPerShare is not { } nav || MarketPricePerShare is not { } price)
                return null;

            // Both inputs can fit in a decimal even when the ratio or its percentage cannot.
            try
            {
                return Math.Round((price - nav) / nav * 100m, 2, MidpointRounding.AwayFromZero);
            }
            catch (OverflowException)
            {
                return null;
            }
        }
    }
}
