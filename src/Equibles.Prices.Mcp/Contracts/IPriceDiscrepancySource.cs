using Equibles.Prices.Data.Models;

namespace Equibles.Prices.Mcp.Contracts;

/// <summary>
/// Optional confirmed price discrepancies: days where one US listing's stored history changes price level without a
/// split. A deployment that verifies stored prices registers an implementation; nothing is registered by default, and
/// weekly and monthly bars are then divided by splits alone.
/// </summary>
public interface IPriceDiscrepancySource
{
    /// <summary>
    /// The first session of each confirmed new price level among <paramref name="bars"/>: every bar a weekly or
    /// monthly answer rolls up, oldest first, each traded and released to the caller. A discrepancy counts only when
    /// the two sessions and closes it was confirmed on are consecutive bars here, the closes as traded do not show the
    /// same change, and no split is recorded between the two. A large step that is merely unexplained never counts. The call runs inside the transaction that read the bars, which can be retried, so an
    /// implementation only reads, and through the same scoped context.
    /// </summary>
    Task<IReadOnlyCollection<DateOnly>> GetPriceDiscrepancies(
        Guid listingId,
        IReadOnlyList<EquityDailyStockPrice> bars,
        CancellationToken cancellationToken = default
    );
}
