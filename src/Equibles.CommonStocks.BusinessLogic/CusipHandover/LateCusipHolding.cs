namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>What one filer holds under a number at a quarter-end, over all its filings for it.</summary>
/// <param name="IsInDollars">The unit of <paramref name="FiledValue"/>; null when the filings use both.</param>
public sealed record LateCusipHolding(long Shares, long FiledValue, bool? IsInDollars)
{
    private const int FloorDollars = 1_000;
    private const int FloorThousands = 50;

    /// <summary>The value in dollars by the unit of the filing date; null without a value or across both units.</summary>
    public decimal? Dollars =>
        FiledValue <= 0 || IsInDollars == null ? null
        : IsInDollars.Value ? FiledValue
        : 1000m * FiledValue;

    /// <summary>The price a share by the unit of the filing date, however small the value.</summary>
    public decimal? UnflooredPrice => Dollars / Shares;

    /// <summary>
    /// The price a share by the unit of the filing date; null when the value is too small in that unit
    /// for its rounding to leave a price.
    /// </summary>
    public decimal? Price => PassesFloor(IsInDollars == true) ? UnflooredPrice : null;

    /// <summary>
    /// The price a share in the unit nearer the live price, under the floor of that unit. The filing
    /// date's unit stands when both are as near, and without a live price.
    /// </summary>
    public decimal? PriceNearest(decimal? livePrice) =>
        (this with { IsInDollars = NearestUnit(livePrice) }).Price;

    /// <summary>Choose before flooring so the importer can retain the screening unit separately.</summary>
    public bool? NearestUnit(decimal? livePrice)
    {
        if (UnflooredPrice is not { } byDate || livePrice is not > 0)
            return IsInDollars;
        var other = IsInDollars.Value ? 1000m * byDate : (decimal)FiledValue / Shares;
        return IsNearer(other, byDate, livePrice.Value) ? !IsInDollars : IsInDollars;
    }

    private bool PassesFloor(bool inDollars) =>
        FiledValue >= (inDollars ? FloorDollars : FloorThousands);

    // By ratio, either way.
    private static bool IsNearer(decimal one, decimal other, decimal live) =>
        Math.Max(one, live) * Math.Min(other, live) < Math.Max(other, live) * Math.Min(one, live);
}
