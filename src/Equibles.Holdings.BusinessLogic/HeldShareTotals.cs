using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// The shares 13F filers report in one stock, options apart from the shares held outright, and the
/// one rule for a row's percentage of the latter. Measure it over every share row the answer covers,
/// on one split basis and before any filter or paging, or a filtered page restates its own percentages.
/// </summary>
public sealed record HeldShareTotals(long TotalShares, long CallShares, long PutShares)
{
    public long OutrightShares => TotalShares - CallShares - PutShares;

    /// <summary>
    /// Null on an option row, since the shares under an option are not held, and null when no filer
    /// holds shares outright.
    /// </summary>
    public double? PercentOfOutright(long shares, OptionType? optionType) =>
        optionType == null && OutrightShares > 0 ? Percentage.Of(shares, OutrightShares) : null;

    public static HeldShareTotals Of<TRow>(
        IEnumerable<TRow> rows,
        Func<TRow, long> shares,
        Func<TRow, OptionType?> optionType
    )
    {
        long total = 0;
        long calls = 0;
        long puts = 0;
        foreach (var row in rows)
        {
            var count = shares(row);
            total += count;
            switch (optionType(row))
            {
                case OptionType.Call:
                    calls += count;
                    break;
                case OptionType.Put:
                    puts += count;
                    break;
            }
        }
        return new HeldShareTotals(total, calls, puts);
    }
}
