using Equibles.Holdings.Repositories;

namespace Equibles.UnitTests.Holdings;

/// <summary>A security that closes at the same price every day, or never has a price.</summary>
internal sealed class ConstantPriceSeries(decimal? price) : IBacktestPriceSeries
{
    public decimal? PriceOn(DateOnly date) => price;

    public bool AreComparable(DateOnly earlier, DateOnly later) => true;
}
