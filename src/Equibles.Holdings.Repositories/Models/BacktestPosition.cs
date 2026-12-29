namespace Equibles.Holdings.Repositories.Models;

public class BacktestPosition
{
    public Guid CommonStockId { get; set; }

    /// <summary>
    /// Exact listed ticker for a sibling security; null means the issuer's primary listing.
    /// </summary>
    public string ListedTicker { get; set; }

    public long Shares { get; set; }

    public long Value { get; set; }

    public bool IsOption { get; set; }

    /// <summary>
    /// Set by the price loader when the exact listing has no usable close on the day this snapshot
    /// is bought (a delisted company the price source no longer serves, or a line priced only from
    /// a later date). The clone cannot hold it, so it is left out of the weights and counted as
    /// untracked in <see cref="BacktestCoverage"/>, exactly like an option leg.
    /// </summary>
    public bool Unpriced { get; set; }

    /// <summary>
    /// Set by the price loader beside <see cref="Unpriced"/> when that is because the listing had
    /// verifiably ended before the day this snapshot is bought, so its last close buys nothing. A
    /// line whose company only changed ticker is left out as <see cref="Unpriced"/> alone.
    /// </summary>
    public bool ListingEnded { get; set; }

    /// <summary>
    /// Set only on the copies a partial run simulates: the price history does not confirm a split
    /// this portfolio would cross, so the rest is bought without the holding. Coverage counts it
    /// as untracked, and <see cref="BacktestResult.LeftOut"/> names it.
    /// </summary>
    public bool LeftOut { get; set; }

    /// <summary>A long position the clone can buy: not an option, valued, priced, and not left out.</summary>
    public bool IsCloneable => !IsOption && !Unpriced && !LeftOut && Value > 0;
}
