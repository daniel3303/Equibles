namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The entity's common share count stated by one filing's per-class cover-page counts on one
/// class-of-stock axis at one date: the one rule every reader of those counts shares.
/// </summary>
internal static class ShareClassTotal
{
    internal const string CommonStockMember = "us-gaap:CommonStockMember";

    // Never part of the outstanding common shares: treasury stock, and the depositary receipt
    // count, which is stated in another unit.
    internal static readonly string[] ExcludedMembers =
    [
        "us-gaap:TreasuryStockMember",
        "us-gaap:TreasuryStockCommonMember",
        "dei:AdrMember",
    ];

    /// <summary>
    /// The sum of the common classes, each member once (its first count), or null when none is one.
    /// <paramref name="notCommon"/> holds the members the report proves to be another security.
    /// </summary>
    public static decimal? Of(
        IEnumerable<(string Member, decimal Value)> counts,
        IReadOnlySet<string> notCommon = null
    )
    {
        var classes = counts
            .Where(count => !ExcludedMembers.Contains(count.Member, StringComparer.Ordinal))
            .GroupBy(count => count.Member, StringComparer.Ordinal)
            .Select(member => (Member: member.Key, member.First().Value))
            .ToList();
        var common = classes.Where(member => notCommon?.Contains(member.Member) != true).ToList();
        if (common.Count == 0)
            return null;

        // A filer's total may include the securities left out, so it is looked for among all of them first.
        var total = common.Sum(member => member.Value);
        var rollUp =
            common.Count > 1 ? RollUp(classes, notCommon) ?? RollUp(common, notCommon) : null;
        return total - (rollUp ?? 0);
    }

    // A member equal to the sum of the others is their roll-up, and counting it doubles the
    // total. Filers use the common-stock member for it, or for their main class beside the
    // others; any other member needs two beside it, since two equal classes prove nothing.
    private static decimal? RollUp(
        List<(string Member, decimal Value)> classes,
        IReadOnlySet<string> notCommon
    )
    {
        var total = classes.Sum(member => member.Value);
        return classes
            .Where(member =>
                notCommon?.Contains(member.Member) != true
                && member.Value * 2 == total
                && (member.Member == CommonStockMember ? classes.Count >= 2 : classes.Count >= 3)
            )
            .Select(member => (decimal?)member.Value)
            .FirstOrDefault();
    }

    /// <summary>
    /// Whether every class the filing names on the axis is stated at <paramref name="asOf"/>: a
    /// class stated only at another date would silently drop out of the total.
    /// </summary>
    public static bool StatesEveryClassAt(
        IEnumerable<(string Member, DateOnly PeriodEnd)> axisFacts,
        DateOnly asOf
    )
    {
        var facts = axisFacts
            .Where(fact => !ExcludedMembers.Contains(fact.Member, StringComparer.Ordinal))
            .ToList();
        var current = facts
            .Where(fact => fact.PeriodEnd == asOf)
            .Select(fact => fact.Member)
            .ToHashSet(StringComparer.Ordinal);
        return facts.All(fact => current.Contains(fact.Member));
    }
}
