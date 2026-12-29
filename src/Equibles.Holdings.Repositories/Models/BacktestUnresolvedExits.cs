using System.Globalization;

namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The holdings whose listing ended while the clone held them. What a holder received for one is
/// not known here, so no sale, payout or loss is assumed. <paramref name="MaximumPercent"/> is the
/// largest share of one quarter's portfolio they make up together, rounded up.
/// </summary>
public sealed record BacktestUnresolvedExits(
    IReadOnlyList<BacktestUnresolvedExit> Holdings,
    decimal MaximumPercent
)
{
    public int Count => Holdings.Count;

    /// <summary>What a surface states beside the figures.</summary>
    public string Note
    {
        get
        {
            var stocks = Holdings.Select(holding => holding.ListedTicker).Distinct().ToList();
            var percent = MaximumPercent.ToString("0.00", CultureInfo.InvariantCulture);
            var (listing, them, stay) =
                Count == 1 ? ("listing", "it", "It stays") : ("listings", "them", "They stay");
            return $"Unresolved exits: {Count} {listing} ended while the clone held {them} "
                + $"({BacktestLeftOut.Name(stocks)}), at most {percent}% of one quarter's portfolio. "
                + $"{stay} at the last traded close until the next rebalance or the end of the window; "
                + "no sale, payout or loss is assumed.";
        }
    }
}
