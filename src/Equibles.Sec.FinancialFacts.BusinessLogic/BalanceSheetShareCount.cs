using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// A filing's balance-sheet share count at one day, with the classes it was summed from; none when the filing states
/// the total itself.
/// </summary>
internal sealed record BalanceSheetShareCount(
    decimal Total,
    DateOnly AsOf,
    IReadOnlyList<(string Member, decimal Value)> Classes
)
{
    public HashSet<string> Members =>
        Classes.Select(line => line.Member).ToHashSet(StringComparer.Ordinal);

    /// <param name="sheet">The filing's balance-sheet counts.</param>
    /// <param name="asOf">
    /// The sheet's own day where the caller knows it; otherwise the count at the filing's most recent day.
    /// </param>
    /// <returns>
    /// The total where the filer states one, otherwise the sum of its classes: filers split this count as they split the
    /// cover page's. Null when the filing states neither.
    /// </returns>
    public static BalanceSheetShareCount Of(FiledShareCounts sheet, DateOnly? asOf = null)
    {
        var total = sheet
            .Totals.Where(fact => fact.Value > 0 && (asOf == null || fact.PeriodEnd == asOf))
            .MaxBy(fact => fact.PeriodEnd);
        if (total != null)
            return new BalanceSheetShareCount(total.Value, total.PeriodEnd, []);

        // Pinned to one axis and one day, each class once, so a restated row never double-counts a class. A class with
        // nothing outstanding is kept, a negative row is not. On a balance sheet the common-stock member is a roll-up
        // that rarely equals the classes beside it to the share, so the equality test of ShareClassTotal cannot tell it.
        // No other class is left out: a sheet that states a class on this concept says that it is common stock.
        var classes = sheet
            .ByClass.Where(fact =>
                fact.Value >= 0 && sheet.MemberOf(fact) != ShareClassTotal.CommonStockMember
            )
            .ToList();
        var latest = asOf is { } day
            ? sheet.Latest(classes.Where(fact => fact.PeriodEnd == day))
            : sheet.LatestDated(classes);
        if (latest == null)
            return null;
        var axisFacts = classes.Where(fact => sheet.AxisOf(fact) == sheet.AxisOf(latest)).ToList();
        if (
            !ShareClassTotal.StatesEveryClassAt(
                axisFacts.Select(fact => (sheet.MemberOf(fact), fact.PeriodEnd)),
                latest.PeriodEnd
            )
        )
            return null;
        var stated = axisFacts
            .Where(fact => fact.PeriodEnd == latest.PeriodEnd)
            .GroupBy(sheet.MemberOf)
            .Select(line => (line.Key, line.First().Value))
            .ToList();
        var sum = stated.Sum(line => line.Value);
        return sum > 0 ? new BalanceSheetShareCount(sum, latest.PeriodEnd, stated) : null;
    }
}
