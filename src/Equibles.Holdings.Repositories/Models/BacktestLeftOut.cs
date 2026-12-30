using System.Globalization;

namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The holdings a partial clone backtest leaves out, each only in the portfolios where it would
/// cross one of <paramref name="Splits"/>. <paramref name="MaximumPercent"/> is the largest share
/// of a portfolio they make up together, rounded up.
/// </summary>
public sealed record BacktestLeftOut(
    IReadOnlyList<BacktestBlockingSplit> Splits,
    decimal MaximumPercent
)
{
    // A large fund can hold dozens of such stocks.
    private const int NamedStocks = 3;

    /// <summary>
    /// What a surface states right beside the figures: they are never shown without it.
    /// </summary>
    public string Note
    {
        get
        {
            var stocks = Splits.Select(split => split.ListedTicker).Distinct().ToList();
            var percent = MaximumPercent.ToString("0.00", CultureInfo.InvariantCulture);
            var splits =
                stocks.Count > 1 ? "their stock splits are"
                : Splits.Count > 1 ? "its stock splits are"
                : "its stock split is";
            return $"Partial: leaves out {Name(stocks)}, at most {percent}% of the portfolio, because {splits} "
                + "not confirmed in our price history. Not used in rankings.";
        }
    }

    internal static string Name(List<string> stocks)
    {
        if (stocks.Count == 1)
            return stocks[0];
        var others = stocks.Count - NamedStocks;
        return others > 0
            ? $"{stocks.Count} stocks ({string.Join(", ", stocks.Take(NamedStocks))} and {others} more)"
            : $"{string.Join(", ", stocks.SkipLast(1))} and {stocks[^1]}";
    }
}
