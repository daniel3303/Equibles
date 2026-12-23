using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;

namespace Equibles.UnitTests.Holdings;

/// <summary>A security that closes at the same price every day, or never has a price.</summary>
internal sealed class ConstantPriceSeries(decimal? price) : IBacktestPriceSeries
{
    public decimal? PriceOn(DateOnly date) => price;

    public DateOnly? CloseDateOn(DateOnly date) => price == null ? null : date;

    public IEnumerable<BacktestBlockingSplit> UncertifiedSplits(DateOnly from, DateOnly to) => [];
}
