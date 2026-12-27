using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// The dated numbers after one that became an alias, and whether the sources give them all. A chain
/// handed over with the number comes first; the proven verdicts and the walk through the fails archive
/// confirm and extend it, or give it when none was handed over.
/// </summary>
public sealed record ConvertedCusipChain(
    IReadOnlyList<ChainedCusip> Numbers,
    LateCusipChainStatus Status
)
{
    /// <summary>What the conversion itself can say, without the archive.</summary>
    /// <param name="hop">What the verdict it acts on says follows.</param>
    /// <param name="handed">The chain its caller has; empty when it has none.</param>
    /// <param name="mainCusip">The issuer's main number; null when none is stored.</param>
    public static ConvertedCusipChain AtConversion(
        CusipHandoverHop hop,
        IReadOnlyList<ChainedCusip> handed,
        string mainCusip
    )
    {
        var first = First(hop);
        // Nobody looked for a number between this one and the main share's yet.
        if (handed.Count == 0)
            return new(first == null ? [] : [first], LateCusipChainStatus.Gap);
        return first == null || handed[0] == first
            ? Reaching(handed, mainCusip)
            : new([], LateCusipChainStatus.Disputed);
    }

    /// <summary>The chain as the stored evidence gives it now.</summary>
    /// <param name="stored">The chain kept so far; empty when there is none.</param>
    /// <param name="hops">The proven verdicts that survive for the number.</param>
    public static ConvertedCusipChain Read(
        string cusip,
        IReadOnlyList<ChainedCusip> stored,
        IReadOnlyCollection<CusipHandoverHop> hops,
        CusipChainWalk walk,
        string mainCusip
    )
    {
        if (hops.Count == 0)
            return stored.Count == 0
                ? new([], LateCusipChainStatus.Unproven)
                : Reaching(walk.Extend(stored), mainCusip);

        var disputed = new ConvertedCusipChain(stored, LateCusipChainStatus.Disputed);
        if (hops.Select(hop => (hop.NextCusip, hop.NextStartsOn)).Distinct().Count() > 1)
            return disputed;
        var hop = hops.First();
        if (First(hop) is not { } first || !walk.CanStart(cusip, hop.Symbol))
            return stored.Count == 0
                ? new([], LateCusipChainStatus.Gap)
                : Reaching(walk.Extend(stored), mainCusip);

        var walked = walk.From(walk.Next(cusip, hop.Symbol));
        if (walked.Count == 0 || walked[0] != first)
            return disputed;
        // One of the two may only be longer than the other. A day the archive moved is the archive's.
        if (stored.Zip(walked).Any(pair => pair.First.Cusip != pair.Second.Cusip))
            return disputed;
        return Reaching(walked.Count >= stored.Count ? walked : stored, mainCusip);
    }

    // The main share's number took over from the last one at some time, so a chain that never reaches it
    // misses a change nobody dated yet.
    private static ConvertedCusipChain Reaching(
        IReadOnlyList<ChainedCusip> numbers,
        string mainCusip
    ) =>
        new(
            numbers,
            mainCusip == null || numbers.Any(number => number.Cusip == mainCusip)
                ? LateCusipChainStatus.Complete
                : LateCusipChainStatus.Gap
        );

    private static ChainedCusip First(CusipHandoverHop hop) =>
        hop is { NextCusip: { } cusip, NextStartsOn: { } startsOn }
            ? new ChainedCusip(cusip, startsOn)
            : null;
}
