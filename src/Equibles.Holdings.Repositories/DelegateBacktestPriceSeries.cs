namespace Equibles.Holdings.Repositories;

/// <summary>A price series answered by the caller's functions; without a second one every pair of days is comparable.</summary>
internal sealed class DelegateBacktestPriceSeries(
    Func<DateOnly, decimal?> priceOn,
    Func<DateOnly, DateOnly, bool> areComparable
) : IBacktestPriceSeries
{
    public decimal? PriceOn(DateOnly date) => priceOn(date);

    public bool AreComparable(DateOnly earlier, DateOnly later) =>
        areComparable == null || areComparable(earlier, later);
}
