using Equibles.CommonStocks.Data.Helpers;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// Decides when an issuer gives up a US ticker another issuer's active listing also holds, from what each
/// issuer's own 12(b) covers register. SEC's ticker directory can name one symbol under two filers (a REIT
/// and its operating partnership, or a company whose old symbol now trades for someone else), and the one
/// source bar written to both lines makes one of them wrong.
/// </summary>
public static class ContestedTickerYield
{
    /// <summary>
    /// True when <paramref name="claimant"/> yields <paramref name="ticker"/> to one of
    /// <paramref name="otherHolders"/>: its own covers moved that security to another symbol, or it never
    /// registered the symbol while another holder's newest cover does. Without another holder it never yields.
    /// </summary>
    public static bool Yields(
        string ticker,
        IReadOnlyCollection<RegisteredSymbol> claimant,
        IReadOnlyCollection<IReadOnlyCollection<RegisteredSymbol>> otherHolders
    )
    {
        var symbol = TickerNormalizer.NormalizeIdentity(ticker);
        if (symbol == null || otherHolders.Count == 0)
            return false;
        var own = claimant.Where(row => row.Symbol == symbol).ToList();
        if (own.Count == 0)
            return otherHolders.Any(holder => IsInNewestCover(holder, symbol));
        // The same registered title moved to a symbol the claimant's newest cover states.
        return own.Any(row =>
            claimant.Any(other =>
                other.Symbol != symbol
                && other.Title == row.Title
                && other.FiledDate > row.FiledDate
                && IsInNewestCover(claimant, other.Symbol)
            )
        );
    }

    private static bool IsInNewestCover(IReadOnlyCollection<RegisteredSymbol> rows, string symbol)
    {
        if (rows.Count == 0)
            return false;
        var newest = rows.Max(row => row.FiledDate);
        return rows.Any(row => row.Symbol == symbol && row.FiledDate == newest);
    }
}
