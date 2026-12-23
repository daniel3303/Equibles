using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.Repositories;

/// <summary>A price series answered by the caller's function, which knows of no split.</summary>
internal sealed class DelegateBacktestPriceSeries(Func<DateOnly, decimal?> priceOn)
    : IBacktestPriceSeries
{
    public decimal? PriceOn(DateOnly date) => priceOn(date);

    public DateOnly? CloseDateOn(DateOnly date) => priceOn(date) == null ? null : date;

    public IEnumerable<BacktestBlockingSplit> UncertifiedSplits(DateOnly from, DateOnly to) => [];
}
