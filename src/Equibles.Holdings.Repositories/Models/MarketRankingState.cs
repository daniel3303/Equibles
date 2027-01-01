namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The generation a market ranking is read from, for process-local caches: compare
/// <see cref="Version"/> and bypass the cache unless <see cref="CanCache"/>.
/// </summary>
public sealed record MarketRankingState(bool IsDirty, MarketRankingVersion Version)
{
    // The combined lane is written whenever either of its quarters is rebuilt, so its rows are
    // their own proof. A closed quarter is proved by its mark, since it can rank no security.
    public bool CanCache =>
        !IsDirty && (Version.IsCombined ? Version.ComputedAt : Version.RankedAt) != null;
}

/// <summary>
/// The stamps that identify one generation of a market ranking; two equal versions read the same rows.
/// </summary>
/// <param name="ComputedAt">The ranking rows' own stamp; null when the lane holds none.</param>
/// <param name="RankedAt">When the current quarter was last ranked; null before the first time.</param>
/// <param name="PreviousRankedAt">
/// The compared quarter's stamp: a pair that is not adjacent is computed from both quarters, and a
/// rebuild of the earlier one leaves the later one's rows alone.
/// </param>
public sealed record MarketRankingVersion(
    bool IsCombined,
    DateTime? ComputedAt,
    DateTime? RankedAt,
    DateTime? PreviousRankedAt
);
