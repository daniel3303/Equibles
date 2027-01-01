using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Prices.Repositories;

/// <summary>
/// Reads the listings holding an unusable adjusted close, each with its boundary. A listing absent from the result has
/// none. Read it in one snapshot with the bars it judges (<c>ReadInOneSnapshot</c>): a history replaced between two reads
/// would pass an adjusted close the other state spoils.
/// </summary>
public static class AdjustedCloseBoundaryExtensions
{
    /// <summary>
    /// The boundaries in a part of <see cref="EquityDailyStockPriceRepository.GetUnusableAdjustedCloses"/>. A part cut by
    /// date must keep every later session: a window that ends before the newest bad one is spoiled by it all the same.
    /// </summary>
    public static async Task<Dictionary<Guid, AdjustedCloseBoundary>> LoadAdjustedCloseBoundaries(
        this IQueryable<EquityDailyStockPrice> unusableAdjustedCloses,
        CancellationToken cancellationToken = default
    )
    {
        var newest = await unusableAdjustedCloses
            .GroupBy(price => price.EquityListingId)
            .Select(group => new { ListingId = group.Key, Date = group.Max(price => price.Date) })
            .ToListAsync(cancellationToken);
        return newest.ToDictionary(
            row => row.ListingId,
            row => new AdjustedCloseBoundary(row.Date)
        );
    }

    public static Task<Dictionary<Guid, AdjustedCloseBoundary>> LoadAdjustedCloseBoundaries(
        this EquityDailyStockPriceRepository repository,
        IReadOnlyCollection<Guid> listingIds,
        CancellationToken cancellationToken = default
    ) =>
        repository
            .GetUnusableAdjustedCloses()
            .Where(price => listingIds.Contains(price.EquityListingId))
            .LoadAdjustedCloseBoundaries(cancellationToken);

    public static async Task<AdjustedCloseBoundary> LoadAdjustedCloseBoundary(
        this EquityDailyStockPriceRepository repository,
        Guid listingId,
        CancellationToken cancellationToken = default
    ) =>
        (
            await repository.LoadAdjustedCloseBoundaries([listingId], cancellationToken)
        ).GetValueOrDefault(listingId);
}
