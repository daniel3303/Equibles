using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>The dated successors of a converted number, and what the surviving evidence supports.</summary>
public sealed record ConvertedCusipChain(
    IReadOnlyList<ChainedCusip> Numbers,
    LateCusipChainStatus Status,
    DateOnly? LastSettledOn
)
{
    /// <summary>An undated alias is watched, but has no sequence of quarter-ends to judge.</summary>
    public LateCusipCandidate Dated(string cusip) =>
        LastSettledOn is { } last ? LateCusipCandidate.After(cusip, last, Numbers) : null;

    /// <summary>What the conversion itself can say, before the next archive walk.</summary>
    public static ConvertedCusipChain AtConversion(
        ProvenPredecessor predecessor,
        IReadOnlyList<ChainedCusip> stored,
        DateOnly? storedLast,
        DateOnly? aliasLast,
        string mainCusip
    )
    {
        var hop = new CusipHandoverHop(
            predecessor.ListedTicker,
            predecessor.NextCusip,
            predecessor.NextStartsOn,
            predecessor.LastSettledOn
        );
        var last = storedLast ?? aliasLast ?? predecessor.LastSettledOn;
        var numbers = Longer(stored, predecessor.Chain);
        if (
            Conflicts(stored, predecessor.Chain)
            || Conflicts(hop, numbers.FirstOrDefault())
            || (aliasLast != null && aliasLast != last)
            || (hop.LastSettledOn != null && hop.LastSettledOn != last)
        )
            return new(stored.Count > 0 ? stored : numbers, LateCusipChainStatus.Disputed, last);

        // A single verdict does not say whether another number traded between it and the main one.
        if (numbers.Count == 0)
            return new(First(hop) is { } first ? [first] : [], LateCusipChainStatus.Gap, last);
        // The caller's walk passes only through numbers the issuer holds, and can find none. What was stored
        // beyond it may be another issuer's by now, except a main number that follows at once. The next
        // archive walk can tell.
        if (numbers.Count > 1 && predecessor.Chain.Count < numbers.Count)
            return new(numbers, LateCusipChainStatus.Gap, last);
        return Reaching(numbers, last, mainCusip);
    }

    /// <summary>The chain as the stored evidence gives it now.</summary>
    public static ConvertedCusipChain Read(
        string cusip,
        IReadOnlyList<ChainedCusip> stored,
        IReadOnlyCollection<CusipHandoverHop> hops,
        CusipChainWalk walk,
        string mainCusip,
        DateOnly? storedLast = null,
        DateOnly? aliasLast = null
    )
    {
        // A candidate can have supplied every stored date without ever proving ownership.
        var last = storedLast ?? aliasLast;
        if (hops.Count == 0)
            return new(stored, LateCusipChainStatus.Unproven, last);

        var starts = hops.Where(hop => walk.CanStart(cusip, hop.Symbol)).ToList();
        // Compare ends only to ends. A quiet interval before the next number starts is legitimate.
        var ends = hops.Select(hop => hop.LastSettledOn)
            .Append(storedLast)
            .Append(aliasLast)
            .Concat(starts.Select(hop => (DateOnly?)walk.LastSettledOn(cusip, hop.Symbol)))
            .Where(day => day != null)
            .Distinct()
            .ToList();
        last ??= ends.FirstOrDefault();
        var disputed = new ConvertedCusipChain(stored, LateCusipChainStatus.Disputed, last);
        if (
            ends.Count > 1
            || hops.Select(hop => hop.NextCusip).OfType<string>().Distinct().Count() > 1
            || hops.Select(hop => hop.NextStartsOn).OfType<DateOnly>().Distinct().Count() > 1
        )
            return disputed;

        IReadOnlyList<ChainedCusip> numbers = stored;
        foreach (var hop in starts)
        {
            var walked = walk.From(walk.Next(cusip, hop.Symbol));
            if (
                Conflicts(numbers, walked)
                || (mainCusip != null && hop.NextCusip != null && !walk.Knows(hop.NextCusip))
            )
                return disputed;
            numbers = Longer(numbers, walked);
        }

        if (hops.Any(hop => Conflicts(hop, numbers.FirstOrDefault())))
            return disputed;
        if (numbers.Count == 0)
            return new([], LateCusipChainStatus.Gap, last);
        // The walk ends before a number that went to another issuer, and a stored chain does not. That
        // issuer's number is never the live one here.
        if (mainCusip != null && numbers.Any(number => !walk.Knows(number.Cusip)))
            return disputed;
        return Reaching(walk.Extend(numbers), last, mainCusip);
    }

    // One source may extend another, but every overlapping number and start day must agree.
    private static bool Conflicts(
        IReadOnlyList<ChainedCusip> one,
        IReadOnlyList<ChainedCusip> other
    ) => one.Zip(other).Any(pair => pair.First != pair.Second);

    private static bool Conflicts(CusipHandoverHop hop, ChainedCusip first) =>
        first != null
        && (
            (hop.NextCusip != null && hop.NextCusip != first.Cusip)
            || (hop.NextStartsOn != null && hop.NextStartsOn != first.StartsOn)
        );

    private static IReadOnlyList<ChainedCusip> Longer(
        IReadOnlyList<ChainedCusip> one,
        IReadOnlyList<ChainedCusip> other
    ) => one.Count >= other.Count ? one : other;

    private static ConvertedCusipChain Reaching(
        IReadOnlyList<ChainedCusip> numbers,
        DateOnly? last,
        string mainCusip
    ) =>
        new(
            numbers,
            last != null && mainCusip != null && numbers[^1].Cusip == mainCusip
                ? LateCusipChainStatus.Complete
                : LateCusipChainStatus.Gap,
            last
        );

    private static ChainedCusip First(CusipHandoverHop hop) =>
        hop is { NextCusip: { } cusip, NextStartsOn: { } startsOn }
            ? new ChainedCusip(cusip, startsOn)
            : null;
}
