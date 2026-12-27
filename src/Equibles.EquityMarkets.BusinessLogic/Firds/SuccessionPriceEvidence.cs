using Equibles.Prices.Data.Models;

namespace Equibles.EquityMarkets.BusinessLogic.Firds;

/// <summary>
/// Whether the stored closes of two lines run on from one to the other. A register names the lines and never how many
/// new shares one old share became, and a split reaches the feed days or weeks after the change, so the prices have to
/// speak on the day. They show that no change of basis is visible, never that one share became one.
/// </summary>
public sealed class SuccessionPriceEvidence
{
    /// <summary>How many calendar days on either side of the change a close still speaks of it: a holiday week.</summary>
    public const int Reach = 10;

    // The new line's first close against each of the old one's last. Real changes of ISIN moved it by up to 1.10 and
    // consolidations by at least 8.8, while the smallest usual split moves it by 1.25.
    private const decimal LargestMove = 1.15m;

    // On a day both lines have, they are one share: the same close to the cent, or apart by the whole ratio of a split.
    private const decimal LargestDifference = 1.01m;

    private readonly List<EquityDailyStockPrice> _before;
    private readonly List<EquityDailyStockPrice> _successor;
    private readonly EquityDailyStockPrice _first;

    private SuccessionPriceEvidence(
        List<EquityDailyStockPrice> before,
        List<EquityDailyStockPrice> successor,
        EquityDailyStockPrice first
    ) => (_before, _successor, _first) = (before, successor, first);

    /// <summary>
    /// The day after the old line's last close. The register can admit a line days before it trades, so a split of the
    /// change can be dated any day from here to <see cref="To"/>.
    /// </summary>
    public DateOnly From => _before.Max(bar => bar.Date).AddDays(1);

    /// <summary>The day of the new line's first close.</summary>
    public DateOnly To => _first.Date;

    /// <summary>
    /// The closes within reach of the change; null while either line has none. A day without a trade repeats an earlier
    /// close, so it is not one.
    /// </summary>
    public static SuccessionPriceEvidence Read(
        IEnumerable<EquityDailyStockPrice> replaced,
        IEnumerable<EquityDailyStockPrice> successor,
        DateOnly effectiveOn
    )
    {
        var before = Traded(replaced)
            .Where(bar => bar.Date < effectiveOn && bar.Date >= effectiveOn.AddDays(-Reach))
            .ToList();
        var after = Traded(successor).ToList();
        var first = after
            .Where(bar => bar.Date >= effectiveOn && bar.Date <= effectiveOn.AddDays(Reach))
            .MinBy(bar => bar.Date);
        return before.Count == 0 || first == null ? null : new(before, after, first);
    }

    /// <summary>
    /// Each of the old line's last closes agrees with the new line's first, and with the new line's own on every day both
    /// have. All are read, not only the last: a feed can restate that one alone to the new basis.
    /// </summary>
    public bool RunsOn()
    {
        var sameDays = _successor.ToLookup(bar => bar.Date);
        return _before.All(bar =>
            Within(bar.Close, _first.Close, LargestMove)
            && sameDays[bar.Date].All(other => Within(bar.Close, other.Close, LargestDifference))
        );
    }

    private static IEnumerable<EquityDailyStockPrice> Traded(
        IEnumerable<EquityDailyStockPrice> bars
    ) => bars.Where(bar => bar.Volume > 0 && bar.Close > 0);

    private static bool Within(decimal one, decimal other, decimal bound) =>
        Math.Max(one, other) <= Math.Min(one, other) * bound;
}
