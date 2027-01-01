namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// One quarter pair ranked one security at a time: the activity and the filer churn of the same
/// rows, in the same order, from one generation.
/// </summary>
public record MarketRanking(
    IReadOnlyList<MarketWideStockActivity> Activity,
    IReadOnlyList<MarketWideStockChurn> Churn
);
