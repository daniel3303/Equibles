using Equibles.Prices.Data.Models;

namespace Equibles.Prices.Data.Prices;

/// <summary>
/// How far one listing's stored adjusted closes cannot be read as prices. A provider applies every adjustment to the
/// whole history before it, so a payment it sizes above the price turns that history negative, and a second one turns
/// the sessions before it positive again. A session at or below zero therefore spoils every earlier one too, whatever
/// their sign, while the sessions after the newest such one carry only later adjustments. Default means none is stored.
/// </summary>
public readonly record struct AdjustedCloseBoundary(DateOnly? UnusableThrough)
{
    public bool IsUsable(DateOnly date, decimal adjustedClose) =>
        adjustedClose > 0 && !(date <= UnusableThrough);

    /// <summary>
    /// The bar's adjusted close, or null when it is no price. Close is not dividend-adjusted, so a caller never puts it
    /// in the gap.
    /// </summary>
    public decimal? Of(EquityDailyStockPrice bar) =>
        IsUsable(bar.Date, bar.AdjustedClose) ? bar.AdjustedClose : null;
}
