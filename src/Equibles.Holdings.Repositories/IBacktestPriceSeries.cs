using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.Repositories;

/// <summary>One security's closes as the simulation reads them, day after day.</summary>
public interface IBacktestPriceSeries
{
    /// <summary>The last close on or before <paramref name="date"/>; null when there is none.</summary>
    decimal? PriceOn(DateOnly date);

    /// <summary>The day that close is from; null when there is none.</summary>
    DateOnly? CloseDateOn(DateOnly date);

    /// <summary>
    /// When the listing verifiably stopped trading; null while it trades and when no end is
    /// verified. The series states no close after it.
    /// </summary>
    BacktestListingEnd ListingEnd => null;

    /// <summary>
    /// The uncertified splits that took effect after the close in force on <paramref name="from"/>
    /// and no later than <paramref name="to"/>. Closes on both sides of one cannot be compared.
    /// </summary>
    IEnumerable<BacktestBlockingSplit> UncertifiedSplits(DateOnly from, DateOnly to);
}
