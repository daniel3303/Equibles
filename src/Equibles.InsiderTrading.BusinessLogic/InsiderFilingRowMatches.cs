using Equibles.InsiderTrading.Data.Models;

namespace Equibles.InsiderTrading.BusinessLogic;

internal static class InsiderFilingRowMatches
{
    // Only fields the historical replay never rewrote can establish a legacy row's identity.
    internal static Dictionary<Guid, InsiderTransaction> Match(
        IReadOnlyList<InsiderTransaction> stored,
        IReadOnlyList<InsiderTransaction> source
    )
    {
        var byOrder = source.ToDictionary(t => t.TransactionOrder);
        if (
            stored.Count == source.Count
            && stored.All(row =>
                byOrder.TryGetValue(row.TransactionOrder, out var candidate)
                && Key(row.SecurityTitle, row.Shares, row.ReportedPricePerShare)
                    == Key(candidate.SecurityTitle, candidate.Shares, candidate.PricePerShare)
            )
        )
            return stored.ToDictionary(row => row.Id, row => byOrder[row.TransactionOrder]);

        var sourceGroups = source
            .GroupBy(row => Key(row.SecurityTitle, row.Shares, row.PricePerShare))
            .ToDictionary(g => g.Key, g => g.ToList());
        var matches = new Dictionary<Guid, InsiderTransaction>();
        foreach (
            var group in stored.GroupBy(row =>
                Key(row.SecurityTitle, row.Shares, row.ReportedPricePerShare)
            )
        )
        {
            if (
                group.Count() == 1
                && sourceGroups.TryGetValue(group.Key, out var candidates)
                && candidates.Count == 1
            )
                matches[group.Single().Id] = candidates[0];
        }
        return matches;
    }

    /// <summary>
    /// <see cref="Match"/>, then the rows whose unchanged evidence several source rows share, such
    /// as two trusts holding the same number of shares. Used where every matched row takes its
    /// content from its source row and every source row ends stored, so which of the alike rows keeps
    /// which id changes nothing. A stored row left out matches no source row at all.
    /// </summary>
    internal static Dictionary<Guid, InsiderTransaction> MatchAll(
        IReadOnlyList<InsiderTransaction> stored,
        IReadOnlyList<InsiderTransaction> source
    )
    {
        var matches = Match(stored, source);
        var taken = matches.Values.ToHashSet();
        var open = stored.Where(row => !matches.ContainsKey(row.Id)).ToList();
        if (open.Count == 0)
            return matches;

        // Rows stored since version 10 keep their source position.
        var byOrder = source.ToDictionary(row => row.TransactionOrder);
        foreach (var row in open.Where(row => row.ParserVersion >= SourcePositionVersion))
            if (
                byOrder.TryGetValue(row.TransactionOrder, out var candidate)
                && Evidence(row, row.ReportedPricePerShare)
                    == Evidence(candidate, candidate.PricePerShare)
                && taken.Add(candidate)
            )
                matches[row.Id] = candidate;

        var free = source
            .Where(row => !taken.Contains(row))
            .OrderBy(row => row.TransactionOrder)
            .GroupBy(row => Evidence(row, row.PricePerShare))
            .ToDictionary(group => group.Key, group => new Queue<InsiderTransaction>(group));
        foreach (
            var row in open.Where(row => !matches.ContainsKey(row.Id))
                .OrderBy(row => row.TransactionOrder)
        )
            if (
                free.TryGetValue(Evidence(row, row.ReportedPricePerShare), out var candidates)
                && candidates.TryDequeue(out var candidate)
            )
                matches[row.Id] = candidate;
        return matches;
    }

    /// <summary>Before this parser version a rejected row used no position, so later rows moved up.</summary>
    internal const int SourcePositionVersion = 10;

    // Every field of a stored row that no re-read has ever rewritten.
    private static (
        string Title,
        long Shares,
        decimal Price,
        long SharesAfter,
        AcquiredDisposed Direction,
        OwnershipNature Ownership
    ) Evidence(InsiderTransaction row, decimal filedPrice) =>
        (
            row.SecurityTitle,
            row.Shares,
            filedPrice,
            row.SharesOwnedAfter,
            row.AcquiredDisposed,
            row.OwnershipNature
        );

    private static (string Title, long Shares, decimal Price) Key(
        string title,
        long shares,
        decimal price
    ) => (title, shares, price);
}
