using System.Globalization;

namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The holdings whose listing ended while the clone held them. What a holder received for one is
/// not known here, so no sale, payout or loss is assumed. <paramref name="MaximumPercent"/> is the
/// largest share of the clone's value they made up together on any one day they were carried, each
/// day measured against that same day's value, and rounded up.
/// </summary>
public sealed record BacktestUnresolvedExits(
    IReadOnlyList<BacktestUnresolvedExit> Holdings,
    decimal MaximumPercent
)
{
    public int Count => Holdings.Count;

    /// <summary>What a surface states beside the figures. A changed ticker is never called an end.</summary>
    public string Note
    {
        get
        {
            var ended = Holdings.Where(holding => holding.RenamedTo == null).ToList();
            var renamed = Holdings.Where(holding => holding.RenamedTo != null).ToList();
            var parts = new List<string>();
            if (ended.Count > 0)
                parts.Add(
                    $"{ended.Count} {(ended.Count == 1 ? "listing" : "listings")} ended while the clone held "
                        + $"{(ended.Count == 1 ? "it" : "them")} ({Name(ended.Select(e => e.ListedTicker))})"
                );
            if (renamed.Count > 0)
                parts.Add(
                    $"{renamed.Count} held {(renamed.Count == 1 ? "company" : "companies")} changed ticker "
                        + $"({Name(renamed.Select(e => $"{e.ListedTicker} to {e.RenamedTo}"))})"
                );
            var percent = MaximumPercent.ToString("0.00", CultureInfo.InvariantCulture);
            return $"Unresolved exits: {string.Join("; ", parts)}. At most {percent}% of the clone's value on any one day "
                + "was carried at a last traded close, until the next rebalance or the end of the window; "
                + "no sale, payout or loss is assumed.";
        }
    }

    private static string Name(IEnumerable<string> stocks) =>
        BacktestLeftOut.Name(stocks.Distinct().ToList());
}
